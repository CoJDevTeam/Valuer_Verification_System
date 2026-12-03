using System.Data;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using ClosedXML.Excel;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Valuer_Verification_System.Data;

namespace Valuer_Verification_System.Services.Notice
{
    // ─────────────────────────────────────────────────────────────────────
    // Models
    // ─────────────────────────────────────────────────────────────────────
    public sealed class UmUser
    {
        public string Username { get; set; } = "";
        public string FullName { get; set; } = "";
        public string? Email { get; set; }
        public string? Sector { get; set; }
    }

    /// <summary>One person of the township list (CANDIDATE_DC) and the UserManagement user they are linked to.</summary>
    public sealed class VerifierLink
    {
        public string VerifierName { get; set; } = "";
        public int Towns { get; set; }
        public string Status { get; set; } = "NotFound";      // Matched | Manual | Multiple | NotFound
        public string? Username { get; set; }
        public string? FullName { get; set; }
        public string? Email { get; set; }
        public string Note { get; set; } = "";
        public List<UmUser> Candidates { get; set; } = new();
        public bool Linked => Status is "Matched" or "Manual";
    }

    public sealed class TownshipImportResult
    {
        public int Towns { get; set; }
        public int Verifiers { get; set; }
        public int Linked { get; set; }
        public List<string> NotLinked { get; set; } = new();
        public string Message { get; set; } = "";
    }

    public sealed class TownshipApplyResult
    {
        public bool ListImported { get; set; }
        public int RowsAllocated { get; set; }
        public int RowsUnassigned { get; set; }
        public int TownsInList { get; set; }
        public List<string> TownsNotInList { get; set; } = new();
        public List<string> VerifiersNotLinked { get; set; } = new();
        public string Message { get; set; } = "";
    }

    public interface ITownshipAllocationService
    {
        Task<TownshipImportResult> ImportAsync(Stream xlsx, string by, CancellationToken ct);
        Task<int> TownCountAsync(CancellationToken ct);
        Task<List<VerifierLink>> VerifiersAsync(CancellationToken ct);
        Task<List<UmUser>> ActiveUsersAsync(CancellationToken ct);
        Task LinkAsync(string verifierName, string username, string by, CancellationToken ct);
        Task UnlinkAsync(string verifierName, CancellationToken ct);

        /// <summary>Sets Username / VALUER / SECTOR in the week table from the township list. Safe to run again.</summary>
        Task<TownshipApplyResult> ApplyToWeekTableAsync(string weekTable, CancellationToken ct);

        /// <summary>Why each of these towns has no valuer (not in the list, or the verifier is not linked to a user).</summary>
        Task<Dictionary<string, string>> ExplainAsync(IEnumerable<string> towns, CancellationToken ct);
    }

    // ─────────────────────────────────────────────────────────────────────
    // Service
    // ─────────────────────────────────────────────────────────────────────
    public sealed class TownshipAllocationService : ITownshipAllocationService
    {
        private static readonly Regex SafeName = new("^[A-Za-z0-9_]+$", RegexOptions.Compiled);
        private static readonly Regex ExtSuffix = new(@"\s+EXT\.?\s*\d+.*$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private readonly VvsDbContext _db;
        private readonly IConfiguration _config;
        private readonly ILogger<TownshipAllocationService> _log;

        public TownshipAllocationService(VvsDbContext db, IConfiguration config, ILogger<TownshipAllocationService> log)
        {
            _db = db; _config = config; _log = log;
        }

        // ── import the township list (Excel) ──────────────────────────────
        public async Task<TownshipImportResult> ImportAsync(Stream xlsx, string by, CancellationToken ct)
        {
            await EnsureTablesAsync(ct);

            using var wb = new XLWorkbook(xlsx);
            var ws = wb.Worksheets.First();
            var header = ws.FirstRowUsed() ?? throw new InvalidOperationException("The sheet is empty.");

            static string N(string s) => Regex.Replace(s ?? "", "[^A-Za-z0-9]", "").ToLowerInvariant();
            int Find(Func<string, bool> pred)
            {
                foreach (var c in header.CellsUsed())
                    if (pred(N(c.GetString()))) return c.Address.ColumnNumber;
                return 0;
            }

            var cTown = Find(h => h == "townnamedesc" || h == "townname");
            var cCode = Find(h => h.StartsWith("townshipcode"));
            var cSector = Find(h => h == "sector");
            var cVerifier = Find(h => h.Contains("candidate"));
            var cArea = Find(h => h.Contains("areamanager"));
            var cSenior = Find(h => h.Contains("seniormanager"));

            if (cTown == 0) throw new InvalidOperationException("Column TOWN_NAME_DESC was not found in the file.");
            if (cVerifier == 0) throw new InvalidOperationException("Column CANDIDATE_DC was not found in the file.");

            var dt = new DataTable();
            foreach (var c in new[] { "TownKey", "TownCode", "TownName", "Sector", "SeniorManager", "AreaManager", "VerifierName", "ImportedAtUtc", "ImportedBy" })
                dt.Columns.Add(c, c == "ImportedAtUtc" ? typeof(DateTime) : typeof(string));

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in ws.RowsUsed().Skip(1))
            {
                var town = row.Cell(cTown).GetString().Trim();
                if (town.Length == 0) continue;
                var key = TownKey(town);
                if (!seen.Add(key)) continue;                       // first one wins

                string? V(int col) { if (col == 0) return null; var s = row.Cell(col).GetString().Trim(); return s.Length == 0 ? null : s; }
                var r = dt.NewRow();
                r["TownKey"] = key;
                r["TownCode"] = (object?)V(cCode) ?? DBNull.Value;
                r["TownName"] = town;
                r["Sector"] = (object?)V(cSector)?.ToUpperInvariant() ?? DBNull.Value;
                r["SeniorManager"] = (object?)V(cSenior) ?? DBNull.Value;
                r["AreaManager"] = (object?)V(cArea) ?? DBNull.Value;
                r["VerifierName"] = (object?)V(cVerifier) ?? DBNull.Value;
                r["ImportedAtUtc"] = DateTime.UtcNow;
                r["ImportedBy"] = by;
                dt.Rows.Add(r);
            }
            if (dt.Rows.Count == 0) throw new InvalidOperationException("No township rows were found in the file.");

            await using (var conn = new SqlConnection(_config.GetConnectionString("DefaultConnection")))
            {
                await conn.OpenAsync(ct);
                await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);
                await using (var del = new SqlCommand("DELETE FROM dbo.TownshipAllocation;", conn, tx)) await del.ExecuteNonQueryAsync(ct);
                using (var bulk = new SqlBulkCopy(conn, SqlBulkCopyOptions.Default, tx) { DestinationTableName = "dbo.TownshipAllocation", BulkCopyTimeout = 300 })
                {
                    foreach (DataColumn c in dt.Columns) bulk.ColumnMappings.Add(c.ColumnName, c.ColumnName);
                    await bulk.WriteToServerAsync(dt, ct);
                }
                await tx.CommitAsync(ct);
            }

            var verifiers = await VerifiersAsync(ct);
            var res = new TownshipImportResult
            {
                Towns = dt.Rows.Count,
                Verifiers = verifiers.Count,
                Linked = verifiers.Count(v => v.Linked),
                NotLinked = verifiers.Where(v => !v.Linked).Select(v => v.VerifierName).ToList()
            };
            res.Message = $"{res.Towns:N0} townships imported with {res.Verifiers} verifier(s); {res.Linked} linked to a UserManagement user"
                        + (res.NotLinked.Count > 0 ? $", {res.NotLinked.Count} still to link: {string.Join(", ", res.NotLinked)}." : ".");
            return res;
        }

        public async Task<int> TownCountAsync(CancellationToken ct)
        {
            await EnsureTablesAsync(ct);
            return Convert.ToInt32(await ScalarAsync("SELECT COUNT(*) FROM dbo.TownshipAllocation", ct));
        }

        // ── verifiers and their link to UserManagement ────────────────────
        public async Task<List<VerifierLink>> VerifiersAsync(CancellationToken ct)
        {
            await EnsureTablesAsync(ct);
            var users = await ActiveUsersAsync(ct);

            var manual = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var rows = new List<(string Name, int Towns)>();
            var conn = _db.Database.GetDbConnection();
            if (conn.State != ConnectionState.Open) await conn.OpenAsync(ct);

            await using (var c = conn.CreateCommand())
            {
                c.CommandText = "SELECT VerifierKey, Username FROM dbo.TownshipVerifierLink";
                await using var rd = await c.ExecuteReaderAsync(ct);
                while (await rd.ReadAsync(ct)) manual[rd.GetString(0)] = rd.GetString(1);
            }
            await using (var c = conn.CreateCommand())
            {
                c.CommandText = "SELECT VerifierName, COUNT(*) FROM dbo.TownshipAllocation WHERE VerifierName IS NOT NULL GROUP BY VerifierName ORDER BY VerifierName";
                await using var rd = await c.ExecuteReaderAsync(ct);
                while (await rd.ReadAsync(ct)) rows.Add((rd.GetString(0), rd.GetInt32(1)));
            }

            return rows.Select(r => Resolve(r.Name, r.Towns, users, manual)).ToList();
        }

        private static VerifierLink Resolve(string name, int towns, List<UmUser> users, Dictionary<string, string> manual)
        {
            var link = new VerifierLink { VerifierName = name, Towns = towns };

            if (manual.TryGetValue(NameKey(name), out var mu))
            {
                var u = users.FirstOrDefault(x => x.Username.Equals(mu, StringComparison.OrdinalIgnoreCase));
                if (u != null)
                {
                    link.Status = "Manual"; link.Username = u.Username; link.FullName = u.FullName; link.Email = u.Email;
                    link.Note = "Linked by the Data Team.";
                    return link;
                }
            }

            var tokens = Tokens(name);
            var exact = users.Where(u => Tokens(u.FullName).SetEquals(tokens)
                                      || Tokens(FirstLast(u.FullName)).SetEquals(tokens)).ToList();
            if (exact.Count == 0)
                exact = users.Where(u => tokens.Count >= 2 && tokens.IsSubsetOf(Tokens(u.FullName))).ToList();   // user has extra names

            if (exact.Count == 1)
            {
                var u = exact[0];
                link.Status = "Matched"; link.Username = u.Username; link.FullName = u.FullName; link.Email = u.Email;
                link.Note = "Matched by full name.";
            }
            else if (exact.Count > 1)
            {
                link.Status = "Multiple"; link.Candidates = exact;
                link.Note = "More than one active user has this name. Pick the right one.";
            }
            else
            {
                link.Status = "NotFound";
                link.Candidates = users.Where(u => tokens.Overlaps(Tokens(u.FullName)) && Tokens(u.FullName).Intersect(tokens).Count() >= 1)
                                       .OrderByDescending(u => Tokens(u.FullName).Intersect(tokens).Count()).Take(6).ToList();
                link.Note = "No active user has this name. Pick the user, or fix the name in UserManagement.";
            }
            return link;
        }

        public async Task<List<UmUser>> ActiveUsersAsync(CancellationToken ct)
        {
            var list = new List<UmUser>();
            var cs = _config.GetConnectionString("UserManagement");
            if (string.IsNullOrWhiteSpace(cs)) return list;

            await using var conn = new SqlConnection(cs);
            await conn.OpenAsync(ct);
            await using var cmd = new SqlCommand(@"
SELECT LTRIM(RTRIM(Username)), FirstName, SecondName, Surname, EmailAddress, Sector
FROM [UserManagement].[dbo].[Users]
WHERE ISNULL(Active, 1) = 1 AND LTRIM(RTRIM(ISNULL(Username, ''))) <> ''", conn);
            await using var rd = await cmd.ExecuteReaderAsync(ct);
            while (await rd.ReadAsync(ct))
            {
                string? S(int i) => rd.IsDBNull(i) ? null : rd.GetValue(i)?.ToString()?.Trim();
                var name = string.Join(" ", new[] { S(1), S(2), S(3) }.Where(x => !string.IsNullOrWhiteSpace(x)));
                list.Add(new UmUser { Username = S(0) ?? "", FullName = name, Email = S(4), Sector = S(5) });
            }
            return list;
        }

        public async Task LinkAsync(string verifierName, string username, string by, CancellationToken ct)
        {
            await EnsureTablesAsync(ct);
            await ExecAsync(@"
MERGE dbo.TownshipVerifierLink AS t
USING (SELECT @k AS VerifierKey) AS s ON t.VerifierKey = s.VerifierKey
WHEN MATCHED THEN UPDATE SET Username = @u, VerifierName = @n, SetBy = @by, SetAtUtc = SYSUTCDATETIME()
WHEN NOT MATCHED THEN INSERT (VerifierKey, VerifierName, Username, SetBy, SetAtUtc) VALUES (@k, @n, @u, @by, SYSUTCDATETIME());",
                ct, ("@k", NameKey(verifierName)), ("@n", verifierName), ("@u", username), ("@by", by));
        }

        public async Task UnlinkAsync(string verifierName, CancellationToken ct)
        {
            await EnsureTablesAsync(ct);
            await ExecAsync("DELETE FROM dbo.TownshipVerifierLink WHERE VerifierKey = @k", ct, ("@k", NameKey(verifierName)));
        }

        // ── apply to a week table ─────────────────────────────────────────
        public async Task<TownshipApplyResult> ApplyToWeekTableAsync(string weekTable, CancellationToken ct)
        {
            await EnsureTablesAsync(ct);
            var res = new TownshipApplyResult();

            var name = (weekTable ?? "").Trim();
            if (name.Contains('.')) name = name[(name.LastIndexOf('.') + 1)..];
            name = name.Trim('[', ']');
            if (!SafeName.IsMatch(name)) throw new InvalidOperationException("Invalid week table name.");
            var table = $"[SECTION_78_NOTICE].[dbo].[{name}]";

            res.TownsInList = await TownCountAsync(ct);
            res.ListImported = res.TownsInList > 0;
            if (!res.ListImported)
            {
                res.Message = "The township list has not been imported, so no valuer was allocated. Import it on the Townships page.";
                return res;
            }

            // list + links
            var list = new Dictionary<string, (string? Sector, string? Verifier)>(StringComparer.OrdinalIgnoreCase);
            var conn = _db.Database.GetDbConnection();
            if (conn.State != ConnectionState.Open) await conn.OpenAsync(ct);
            await using (var c = conn.CreateCommand())
            {
                c.CommandText = "SELECT TownKey, Sector, VerifierName FROM dbo.TownshipAllocation";
                await using var rd = await c.ExecuteReaderAsync(ct);
                while (await rd.ReadAsync(ct))
                    list[rd.GetString(0)] = (rd.IsDBNull(1) ? null : rd.GetString(1), rd.IsDBNull(2) ? null : rd.GetString(2));
            }
            var links = (await VerifiersAsync(ct)).ToDictionary(v => v.VerifierName, StringComparer.OrdinalIgnoreCase);

            // columns of the week table
            var cols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            await using (var c = conn.CreateCommand())
            {
                c.CommandText = "SELECT name FROM [SECTION_78_NOTICE].sys.columns WHERE object_id = OBJECT_ID(@t)";
                P(c, "@t", table);
                await using var rd = await c.ExecuteReaderAsync(ct);
                while (await rd.ReadAsync(ct)) cols.Add(rd.GetString(0));
            }
            foreach (var need in new[] { "TOWN_NAME_DESC", "VALUER", "Username", "SECTOR" })
                if (!cols.Contains(need)) throw new InvalidOperationException($"Column {need} is missing in {name}.");

            // keep the valuer the extract came with (LIS) before we overwrite VALUER
            if (!cols.Contains("LIS_VALUER"))
            {
                await ExecAsync($"ALTER TABLE {table} ADD [LIS_VALUER] nvarchar(200) NULL;", ct);
                cols.Add("LIS_VALUER");
            }
            await ExecAsync($"UPDATE {table} SET [LIS_VALUER] = [VALUER] WHERE [LIS_VALUER] IS NULL;", ct);

            // distinct towns of the week table with their row counts
            var towns = new List<(string Town, int Rows)>();
            await using (var c = conn.CreateCommand())
            {
                c.CommandText = $"SELECT LTRIM(RTRIM(ISNULL(TOWN_NAME_DESC, N''))), COUNT(*) FROM {table} GROUP BY LTRIM(RTRIM(ISNULL(TOWN_NAME_DESC, N'')))";
                await using var rd = await c.ExecuteReaderAsync(ct);
                while (await rd.ReadAsync(ct)) towns.Add((rd.GetString(0), rd.GetInt32(1)));
            }

            var hasEmail = cols.Contains("ResolvedValuerEmail");
            var notInList = new List<string>(); var notLinked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var (town, rows) in towns)
            {
                (string? Sector, string? Verifier) hit = default; var found = false;
                var key = TownKey(town);
                if (list.TryGetValue(key, out hit)) found = true;
                else
                {
                    var parent = TownKey(ExtSuffix.Replace(town, ""));           // NORTH RIDING EXT.11 -> NORTH RIDING
                    if (parent != key && list.TryGetValue(parent, out hit)) found = true;
                }

                string username = "", valuer = "Unassigned", email = ""; string? sector = null;
                if (!found || string.IsNullOrWhiteSpace(hit.Verifier))
                {
                    notInList.Add(town); res.RowsUnassigned += rows;
                }
                else
                {
                    sector = hit.Sector;
                    links.TryGetValue(hit.Verifier!, out var l);
                    if (l != null && l.Linked)
                    {
                        username = l.Username ?? ""; valuer = l.FullName ?? hit.Verifier!; email = l.Email ?? "";
                        res.RowsAllocated += rows;
                    }
                    else
                    {
                        valuer = hit.Verifier!;                                  // known verifier, but no user to log in as
                        notLinked.Add(hit.Verifier!); res.RowsUnassigned += rows;
                    }
                }

                var sql = $@"UPDATE {table} SET [Username] = @u, [VALUER] = @v"
                        + (sector != null ? ", [SECTOR] = @s" : "")
                        + (hasEmail ? ", [ResolvedValuerEmail] = NULLIF(@e, N'')" : "")
                        + " WHERE LTRIM(RTRIM(ISNULL(TOWN_NAME_DESC, N''))) = @t;";
                var ps = new List<(string, object?)> { ("@u", username), ("@v", valuer), ("@t", town) };
                if (sector != null) ps.Add(("@s", sector));
                if (hasEmail) ps.Add(("@e", email));
                await ExecAsync(sql, ct, ps.ToArray());
            }

            res.TownsNotInList = notInList.OrderBy(x => x).ToList();
            res.VerifiersNotLinked = notLinked.OrderBy(x => x).ToList();
            res.Message = $"{res.RowsAllocated:N0} row(s) allocated by township"
                        + (res.RowsUnassigned > 0 ? $", {res.RowsUnassigned:N0} left unassigned" : "")
                        + (notInList.Count > 0 ? $" ({notInList.Count} town(s) not in the township list)" : "")
                        + (notLinked.Count > 0 ? $"; verifier(s) not linked to a user: {string.Join(", ", res.VerifiersNotLinked)}" : "") + ".";
            return res;
        }

        public async Task<Dictionary<string, string>> ExplainAsync(IEnumerable<string> towns, CancellationToken ct)
        {
            var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var list = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            var conn = _db.Database.GetDbConnection();
            if (conn.State != ConnectionState.Open) await conn.OpenAsync(ct);
            await using (var c = conn.CreateCommand())
            {
                c.CommandText = "SELECT TownKey, VerifierName FROM dbo.TownshipAllocation";
                await using var rd = await c.ExecuteReaderAsync(ct);
                while (await rd.ReadAsync(ct)) list[rd.GetString(0)] = rd.IsDBNull(1) ? null : rd.GetString(1);
            }
            var links = (await VerifiersAsync(ct)).ToDictionary(v => v.VerifierName, StringComparer.OrdinalIgnoreCase);

            foreach (var t in towns)
            {
                string? v = null;
                var found = list.TryGetValue(TownKey(t), out v) || list.TryGetValue(TownKey(ExtSuffix.Replace(t, "")), out v);
                if (!found)
                    d[t] = "not in the township list";
                else if (string.IsNullOrWhiteSpace(v)) d[t] = "no verifier in the list";
                else if (!links.TryGetValue(v!, out var l) || !l.Linked) d[t] = $"{v} is not linked to a user";
                else d[t] = "";
            }
            return d;
        }

        // ── helpers ───────────────────────────────────────────────────────
        public static string TownKey(string s) => Regex.Replace((s ?? "").Trim().ToUpperInvariant(), @"\s+", " ");
        private static string NameKey(string s) => string.Join(" ", Tokens(s).OrderBy(x => x, StringComparer.Ordinal));

        private static HashSet<string> Tokens(string s)
        {
            var d = (s ?? "").Normalize(NormalizationForm.FormD);
            var sb = new StringBuilder();
            foreach (var ch in d)
                if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark)
                    sb.Append(char.IsLetter(ch) ? char.ToLowerInvariant(ch) : ' ');
            return sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet();
        }

        private static string FirstLast(string full)
        {
            var p = full.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            return p.Length <= 2 ? full : p[0] + " " + p[^1];
        }

        private static void P(System.Data.Common.DbCommand c, string n, object? v)
        {
            var p = c.CreateParameter(); p.ParameterName = n; p.Value = v ?? DBNull.Value; c.Parameters.Add(p);
        }

        private async Task ExecAsync(string sql, CancellationToken ct, params (string, object?)[] ps)
        {
            var conn = _db.Database.GetDbConnection();
            if (conn.State != ConnectionState.Open) await conn.OpenAsync(ct);
            await using var c = conn.CreateCommand();
            c.CommandText = sql; c.CommandTimeout = 300;
            foreach (var (n, v) in ps) P(c, n, v);
            await c.ExecuteNonQueryAsync(ct);
        }

        private async Task<object?> ScalarAsync(string sql, CancellationToken ct)
        {
            var conn = _db.Database.GetDbConnection();
            if (conn.State != ConnectionState.Open) await conn.OpenAsync(ct);
            await using var c = conn.CreateCommand();
            c.CommandText = sql;
            return await c.ExecuteScalarAsync(ct);
        }

        private async Task EnsureTablesAsync(CancellationToken ct)
        {
            await ExecAsync(@"
IF OBJECT_ID('dbo.TownshipAllocation', 'U') IS NULL
CREATE TABLE dbo.TownshipAllocation (
    Id            int IDENTITY(1,1) PRIMARY KEY,
    TownKey       nvarchar(200) NOT NULL,
    TownCode      nvarchar(50)  NULL,
    TownName      nvarchar(200) NOT NULL,
    Sector        nvarchar(50)  NULL,
    SeniorManager nvarchar(200) NULL,
    AreaManager   nvarchar(200) NULL,
    VerifierName  nvarchar(200) NULL,
    ImportedAtUtc datetime2     NOT NULL,
    ImportedBy    nvarchar(128) NULL
);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_TownshipAllocation_TownKey')
    CREATE UNIQUE INDEX IX_TownshipAllocation_TownKey ON dbo.TownshipAllocation (TownKey);
IF OBJECT_ID('dbo.TownshipVerifierLink', 'U') IS NULL
CREATE TABLE dbo.TownshipVerifierLink (
    VerifierKey  nvarchar(200) NOT NULL PRIMARY KEY,
    VerifierName nvarchar(200) NOT NULL,
    Username     nvarchar(200) NOT NULL,
    SetBy        nvarchar(128) NULL,
    SetAtUtc     datetime2     NOT NULL
);", ct);
        }
    }
}
