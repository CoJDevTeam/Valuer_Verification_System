using System.Data;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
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

    /// <summary>A person named in the township table (verifier, area manager or senior manager) and the UserManagement user they are linked to.</summary>
    public sealed class VerifierLink
    {
        public string VerifierName { get; set; } = "";
        public string Role { get; set; } = "Verifier";       // Verifier | Area Manager | Senior Manager
        public int Towns { get; set; }
        public string Status { get; set; } = "NotFound";      // Matched | Manual | Multiple | NotFound
        public string? Username { get; set; }
        public string? FullName { get; set; }
        public string? Email { get; set; }
        public string Note { get; set; } = "";
        public List<UmUser> Candidates { get; set; } = new();
        public bool Linked => Status is "Matched" or "Manual";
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
        /// <summary>Name of the township table in the VVS database (Townships:Table, default Township_2026).</summary>
        string TableName { get; }
        Task<int> TownCountAsync(CancellationToken ct);

        /// <summary>Everyone in the township table by role, with the UserManagement user they match.</summary>
        Task<List<VerifierLink>> PeopleAsync(CancellationToken ct);

        /// <summary>Only the verifiers (CANDIDATE_DC).</summary>
        Task<List<VerifierLink>> VerifiersAsync(CancellationToken ct);

        Task<List<UmUser>> ActiveUsersAsync(CancellationToken ct);
        Task LinkAsync(string personName, string username, string by, CancellationToken ct);
        Task UnlinkAsync(string personName, CancellationToken ct);

        /// <summary>Sets Username / VALUER / SECTOR in the week table from the township table. Safe to run again.</summary>
        Task<TownshipApplyResult> ApplyToWeekTableAsync(string weekTable, CancellationToken ct);

        /// <summary>Why each of these towns has no valuer (not in the table, or the verifier is not linked to a user).</summary>
        Task<Dictionary<string, string>> ExplainAsync(IEnumerable<string> towns, CancellationToken ct);
    }

    // ─────────────────────────────────────────────────────────────────────
    // Service
    // ─────────────────────────────────────────────────────────────────────
    public sealed class TownshipAllocationService : ITownshipAllocationService
    {
        private static readonly Regex SafeName = new("^[A-Za-z0-9_]+$", RegexOptions.Compiled);
        private static readonly Regex ExtSuffix = new(@"\s+EXT\.?\s*\d+.*$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private sealed record TownRow(string Key, string Town, string? Sector, string? Senior, string? Area, string? Verifier);

        private readonly VvsDbContext _db;
        private readonly IConfiguration _config;

        public TownshipAllocationService(VvsDbContext db, IConfiguration config)
        {
            _db = db; _config = config;
        }

        public string TableName
        {
            get
            {
                var t = (_config["Townships:Table"] ?? "Township_2026").Trim();
                return SafeName.IsMatch(t) ? t : "Township_2026";
            }
        }

        private string Table => $"[dbo].[{TableName}]";

        // ── read the township table ───────────────────────────────────────
        private async Task<bool> TableExistsAsync(CancellationToken ct)
            => Convert.ToInt32(await ScalarAsync($"SELECT CASE WHEN OBJECT_ID('dbo.{TableName}', 'U') IS NULL THEN 0 ELSE 1 END", ct)) == 1;

        public async Task<int> TownCountAsync(CancellationToken ct)
            => await TableExistsAsync(ct) ? Convert.ToInt32(await ScalarAsync($"SELECT COUNT(*) FROM {Table}", ct)) : 0;

        private async Task<List<TownRow>> LoadTownsAsync(CancellationToken ct)
        {
            var rows = new List<TownRow>();
            if (!await TableExistsAsync(ct)) return rows;

            var conn = _db.Database.GetDbConnection();
            if (conn.State != ConnectionState.Open) await conn.OpenAsync(ct);

            // the column names have odd spaces ("NEW Allocation _ CANDIDATE_DC"), so find them by meaning
            var cols = new List<string>();
            await using (var c = conn.CreateCommand())
            {
                c.CommandText = "SELECT name FROM sys.columns WHERE object_id = OBJECT_ID(@t) ORDER BY column_id";
                P(c, "@t", $"dbo.{TableName}");
                await using var rd = await c.ExecuteReaderAsync(ct);
                while (await rd.ReadAsync(ct)) cols.Add(rd.GetString(0));
            }

            static string N(string s) => Regex.Replace(s ?? "", "[^A-Za-z0-9]", "").ToLowerInvariant();
            string? Find(Func<string, bool> pred) => cols.FirstOrDefault(c => pred(N(c)));
            static string Q(string c) => "[" + c.Replace("]", "]]") + "]";

            var cTown = Find(h => h == "townnamedesc" || h == "townname")
                        ?? throw new InvalidOperationException($"Column TOWN_NAME_DESC is missing in {TableName}.");
            var cVerifier = Find(h => h.Contains("candidate"))
                            ?? throw new InvalidOperationException($"Column CANDIDATE_DC is missing in {TableName}.");
            var cSector = Find(h => h == "sector");
            var cArea = Find(h => h.Contains("areamanager"));
            var cSenior = Find(h => h.Contains("seniormanager"));

            string Sel(string? c) => c == null ? "CAST(NULL AS nvarchar(200))" : $"LTRIM(RTRIM(CONVERT(nvarchar(200), {Q(c)})))";

            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"SELECT {Sel(cTown)}, {Sel(cSector)}, {Sel(cSenior)}, {Sel(cArea)}, {Sel(cVerifier)} FROM {Table}";
            await using var r = await cmd.ExecuteReaderAsync(ct);

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while (await r.ReadAsync(ct))
            {
                string? S(int i) { if (r.IsDBNull(i)) return null; var s = r.GetString(i).Trim(); return s.Length == 0 ? null : s; }
                var town = S(0);
                if (town == null) continue;
                var key = TownKey(town);
                if (!seen.Add(key)) continue;                                   // first one wins
                rows.Add(new TownRow(key, town, S(1)?.ToUpperInvariant(), S(2), S(3), S(4)));
            }
            return rows;
        }

        // ── people and their link to UserManagement ───────────────────────
        public async Task<List<VerifierLink>> PeopleAsync(CancellationToken ct)
        {
            await EnsureTablesAsync(ct);
            var towns = await LoadTownsAsync(ct);
            var users = await ActiveUsersAsync(ct);
            var manual = await ManualLinksAsync(ct);

            var list = new List<VerifierLink>();
            void Add(string role, Func<TownRow, string?> pick)
            {
                foreach (var g in towns.Select(t => (Name: pick(t), t)).Where(x => x.Name != null).GroupBy(x => NameKey(x.Name!)).OrderBy(g => g.First().Name))
                {
                    var l = Resolve(g.First().Name!, g.Count(), users, manual);
                    l.Role = role;
                    list.Add(l);
                }
            }
            Add("Verifier", t => t.Verifier);
            Add("Area Manager", t => t.Area);
            Add("Senior Manager", t => t.Senior);
            return list;
        }

        public async Task<List<VerifierLink>> VerifiersAsync(CancellationToken ct)
            => (await PeopleAsync(ct)).Where(p => p.Role == "Verifier").ToList();

        private async Task<Dictionary<string, string>> ManualLinksAsync(CancellationToken ct)
        {
            var manual = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var conn = _db.Database.GetDbConnection();
            if (conn.State != ConnectionState.Open) await conn.OpenAsync(ct);
            await using var c = conn.CreateCommand();
            c.CommandText = "SELECT VerifierKey, Username FROM dbo.TownshipVerifierLink";
            await using var rd = await c.ExecuteReaderAsync(ct);
            while (await rd.ReadAsync(ct)) manual[rd.GetString(0)] = rd.GetString(1);
            return manual;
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
                link.Candidates = users.Where(u => Tokens(u.FullName).Intersect(tokens).Any())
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

        public async Task LinkAsync(string personName, string username, string by, CancellationToken ct)
        {
            await EnsureTablesAsync(ct);
            await ExecAsync(@"
MERGE dbo.TownshipVerifierLink AS t
USING (SELECT @k AS VerifierKey) AS s ON t.VerifierKey = s.VerifierKey
WHEN MATCHED THEN UPDATE SET Username = @u, VerifierName = @n, SetBy = @by, SetAtUtc = SYSUTCDATETIME()
WHEN NOT MATCHED THEN INSERT (VerifierKey, VerifierName, Username, SetBy, SetAtUtc) VALUES (@k, @n, @u, @by, SYSUTCDATETIME());",
                ct, ("@k", NameKey(personName)), ("@n", personName), ("@u", username), ("@by", by));
        }

        public async Task UnlinkAsync(string personName, CancellationToken ct)
        {
            await EnsureTablesAsync(ct);
            await ExecAsync("DELETE FROM dbo.TownshipVerifierLink WHERE VerifierKey = @k", ct, ("@k", NameKey(personName)));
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

            var townRows = await LoadTownsAsync(ct);
            res.TownsInList = townRows.Count;
            res.ListImported = townRows.Count > 0;
            if (!res.ListImported)
            {
                res.Message = $"The township table dbo.{TableName} is missing or empty, so no valuer was allocated.";
                return res;
            }

            var list = townRows.ToDictionary(t => t.Key, StringComparer.OrdinalIgnoreCase);
            var links = (await VerifiersAsync(ct)).ToDictionary(v => NameKey(v.VerifierName), StringComparer.OrdinalIgnoreCase);

            var conn = _db.Database.GetDbConnection();
            if (conn.State != ConnectionState.Open) await conn.OpenAsync(ct);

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

            // keep the valuer the extract came with (LIS) before VALUER is overwritten
            if (!cols.Contains("LIS_VALUER"))
            {
                await ExecAsync($"ALTER TABLE {table} ADD [LIS_VALUER] nvarchar(200) NULL;", ct);
                cols.Add("LIS_VALUER");
            }
            await ExecAsync($"UPDATE {table} SET [LIS_VALUER] = [VALUER] WHERE [LIS_VALUER] IS NULL;", ct);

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
                TownRow? hit = null;
                if (!list.TryGetValue(TownKey(town), out hit))
                    list.TryGetValue(TownKey(ExtSuffix.Replace(town, "")), out hit);          // NORTH RIDING EXT.11 -> NORTH RIDING

                string username = "", valuer = "Unassigned", email = ""; string? sector = null;
                if (hit == null || string.IsNullOrWhiteSpace(hit.Verifier))
                {
                    notInList.Add(town); res.RowsUnassigned += rows;
                }
                else
                {
                    sector = hit.Sector;
                    if (links.TryGetValue(NameKey(hit.Verifier), out var l) && l.Linked)
                    {
                        username = l.Username ?? ""; valuer = l.FullName ?? hit.Verifier; email = l.Email ?? "";
                        res.RowsAllocated += rows;
                    }
                    else
                    {
                        valuer = hit.Verifier;                                   // known verifier, but no user to sign in as
                        notLinked.Add(hit.Verifier); res.RowsUnassigned += rows;
                    }
                }

                var sql = $"UPDATE {table} SET [Username] = @u, [VALUER] = @v"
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
                        + (notInList.Count > 0 ? $" ({notInList.Count} town(s) not in {TableName})" : "")
                        + (notLinked.Count > 0 ? $"; verifier(s) not linked to a user: {string.Join(", ", res.VerifiersNotLinked)}" : "") + ".";
            return res;
        }

        public async Task<Dictionary<string, string>> ExplainAsync(IEnumerable<string> towns, CancellationToken ct)
        {
            var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var list = (await LoadTownsAsync(ct)).ToDictionary(t => t.Key, StringComparer.OrdinalIgnoreCase);
            var links = (await VerifiersAsync(ct)).ToDictionary(v => NameKey(v.VerifierName), StringComparer.OrdinalIgnoreCase);

            foreach (var t in towns)
            {
                TownRow? hit = null;
                if (!list.TryGetValue(TownKey(t), out hit))
                    list.TryGetValue(TownKey(ExtSuffix.Replace(t, "")), out hit);

                if (hit == null) d[t] = $"not in {TableName}";
                else if (string.IsNullOrWhiteSpace(hit.Verifier)) d[t] = "no verifier in the township table";
                else if (!links.TryGetValue(NameKey(hit.Verifier), out var l) || !l.Linked) d[t] = $"{hit.Verifier} is not linked to a user";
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
            => await ExecAsync(@"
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
