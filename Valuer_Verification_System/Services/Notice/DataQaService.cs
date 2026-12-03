using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;
using Valuer_Verification_System.Data;
using Valuer_Verification_System.Infrastructure.Configuration;

namespace Valuer_Verification_System.Services.Notice
{
    // ═════════════════════════════════════════════════════════════════════
    // Result model (also stored as JSON in dbo.DataQaRun)
    // ═════════════════════════════════════════════════════════════════════
    public sealed class DataQaCheck
    {
        public string Group { get; set; } = "";
        public string Name { get; set; } = "";
        public string Status { get; set; } = "Pass";      // Pass | Warn | Fail | Info
        public string Detail { get; set; } = "";
    }

    public sealed class DataQaStep
    {
        public string Step { get; set; } = "";
        public bool Success { get; set; }
        public int Rows { get; set; }
        public decimal Seconds { get; set; }
        public string? Error { get; set; }
        public DateTime? FinishedAtUtc { get; set; }
    }

    public sealed class DataQaColumn
    {
        public string Column { get; set; } = "";
        public string Level { get; set; } = "";           // Required | Expected | SendDay
        public bool Exists { get; set; }
        public int Total { get; set; }
        public int Filled { get; set; }
        public int Blank => Total - Filled;
        public decimal Percent => Total <= 0 ? 0 : Math.Round(100m * Filled / Total, 1);
        public string Status { get; set; } = "Pass";
        public string Note { get; set; } = "";
    }

    public sealed class DataQaSector
    {
        public string Sector { get; set; } = "";
        public int Rows { get; set; }
        public int Properties { get; set; }
        public int Valuers { get; set; }
        public int RowsWithoutValuer { get; set; }
        public int Managers { get; set; }
    }

    public sealed class DataQaResult
    {
        public int Id { get; set; }
        public int BatchId { get; set; }
        public string BatchName { get; set; } = "";
        public string WeekTable { get; set; } = "";
        public string Extract { get; set; } = "";
        public string Week { get; set; } = "";
        public DateTime RanAtUtc { get; set; }
        public string RanBy { get; set; } = "";
        public int RawRows { get; set; }
        public int TableRows { get; set; }
        public List<DataQaCheck> Checks { get; set; } = new();
        public List<DataQaStep> Steps { get; set; } = new();
        public List<DataQaColumn> Columns { get; set; } = new();
        public List<DataQaSector> Sectors { get; set; } = new();
        public string? PdfPath { get; set; }
        public string? AcceptedBy { get; set; }
        public DateTime? AcceptedAtUtc { get; set; }
        public string? AcceptReason { get; set; }

        public int Fails => Checks.Count(c => c.Status == "Fail");
        public int Warnings => Checks.Count(c => c.Status == "Warn");
        public int Passes => Checks.Count(c => c.Status == "Pass");
        public bool Passed => Fails == 0;
        /// <summary>The Data Team may carry on to the managers: no failed check, or the failures were accepted with a reason.</summary>
        public bool CanContinue => Passed || AcceptedBy != null;
    }

    public interface IDataQaService
    {
        /// <summary>Runs every check on the batch's week table, saves the PDF next to the extract and stores the result.</summary>
        Task<DataQaResult> RunAsync(int batchId, string by, CancellationToken ct);

        /// <summary>The newest QA run of the batch, or null if none was run yet.</summary>
        Task<DataQaResult?> LatestAsync(int batchId, CancellationToken ct);

        /// <summary>Data Manager accepts the failed checks (with a written reason). The PDF is re-saved with that note.</summary>
        Task<DataQaResult> AcceptAsync(int batchId, string by, string reason, CancellationToken ct);

        Task<bool> CanContinueAsync(int batchId, CancellationToken ct);
    }

    // ═════════════════════════════════════════════════════════════════════
    // Service
    // ═════════════════════════════════════════════════════════════════════
    public sealed class DataQaService : IDataQaService
    {
        private static readonly Regex SafeName = new("^[A-Za-z0-9_]+$", RegexOptions.Compiled);

        // Columns that MUST be 100% filled on Monday, before anything goes to the valuers.
        private static readonly (string Label, string[] Alts)[] Required =
        {
            ("VALUATION_KEY", new[] { "VALUATION_KEY" }),
            ("SECTOR",        new[] { "SECTOR" }),
            ("VALUER",        new[] { "VALUER" }),
            ("Username",      new[] { "Username" }),
            // filled by the cleaning steps at import, so the notice can be sent without populating anything again
            ("PROPERTY_DESCRIPTION", new[] { "PROPERTY_DESCRIPTION" }),
            ("OwnerS_Name",          new[] { "OwnerS_Name", "OWNER_NAME" }),
            ("LETTER_DATE",          new[] { "LETTER_DATE" }),
            ("REVIEW_OPEN_DATE",     new[] { "REVIEW_OPEN_DATE" }),
            ("REVIEW_CLOSE_DATE",    new[] { "REVIEW_CLOSE_DATE" }),
        };

        // Should be filled; a gap is a warning, not a stop.
        private static readonly (string Label, string[] Alts)[] Expected =
        {
            ("TOWN_NAME_DESC",  new[] { "TOWN_NAME_DESC" }),
            ("PROPERTY_ID",     new[] { "PROPERTY_ID" }),
            ("UNIT_KEY",        new[] { "UNIT_KEY" }),
            ("MARKET_VALUE",    new[] { "MARKET_VALUE" }),
            ("VALUATION_DATE",  new[] { "VALUATION_DATE" }),
            ("SendNotices",     new[] { "SendNotices", "SEND_NOTICES", "SendNotice", "SEND_NOTICE", "SEND NOTICE?" }),
            ("PREMISE_ID",      new[] { "PREMISE_ID" }),
            ("UNIT_TYPE",       new[] { "UNIT_TYPE" }),
            ("PREMISE_ADDRESS", new[] { "PREMISE_ADDRESS" }),
        };

        // Other notice columns. Not every property has them (a company has no e-mail, a freehold erf has no scheme),
        // so they are shown for information and never stop the run.
        private static readonly (string Label, string[] Alts)[] SendDay =
        {
            ("ERF",                   new[] { "ERF" }),
            ("ADDR1",                 new[] { "ADDR1" }),
            ("ADDR2",                 new[] { "ADDR2" }),
            ("EMAIL_IND",             new[] { "EMAIL_IND" }),
            ("EMAIL_ADDR",            new[] { "EMAIL_ADDR" }),
            ("LIS_STREET_ADDRESS",    new[] { "LIS_STREET_ADDRESS" }),
            ("PHYSICAL_ADDRESS",      new[] { "PHYSICAL_ADDRESS" }),
            ("COJ_OWNED",             new[] { "COJ_OWNED" }),
            ("USABLE",                new[] { "USABLE" }),
            ("SCHEME_NAME_DESC",      new[] { "SCHEME_NAME_DESC" }),
            ("SAP_DATA",              new[] { "SAP_DATA" }),
        };

        private readonly VvsDbContext _db;
        private readonly IConfiguration _config;
        private readonly StorageSettings _storage;
        private readonly ILogger<DataQaService> _log;
        private readonly ITownshipAllocationService _townships;

        static DataQaService() => QuestPDF.Settings.License = LicenseType.Community;

        public DataQaService(VvsDbContext db, IConfiguration config, IOptions<StorageSettings> storage, ILogger<DataQaService> log,
            ITownshipAllocationService townships)
        {
            _db = db; _config = config; _storage = storage.Value; _log = log; _townships = townships;
        }

        // ── run ───────────────────────────────────────────────────────────
        public async Task<DataQaResult> RunAsync(int batchId, string by, CancellationToken ct)
        {
            var batch = await _db.Batches.AsNoTracking().Include(b => b.WeekWindow).FirstOrDefaultAsync(b => b.Id == batchId, ct)
                        ?? throw new InvalidOperationException("Batch not found.");

            var name = (batch.CleanWeekTableName ?? "").Trim();
            if (name.Contains('.')) name = name[(name.LastIndexOf('.') + 1)..];
            name = name.Trim('[', ']');
            if (name.Length == 0) throw new InvalidOperationException("The week table has not been created yet. Run the clean first.");
            if (!SafeName.IsMatch(name)) throw new InvalidOperationException("Invalid week table name.");

            var file = await _db.ExtractFiles.AsNoTracking().FirstOrDefaultAsync(x => x.BatchId == batchId, ct);
            var table = $"[SECTION_78_NOTICE].[dbo].[{name}]";

            var r = new DataQaResult
            {
                BatchId = batch.Id,
                BatchName = batch.BatchName,
                WeekTable = name,
                Extract = file?.OriginalFileName ?? "",
                Week = $"{batch.WeekWindow.WeekStart:yyyy-MM-dd} to {batch.WeekWindow.WeekEnd:yyyy-MM-dd}",
                RanAtUtc = DateTime.UtcNow,
                RanBy = by
            };

            var conn = _db.Database.GetDbConnection();
            if (conn.State != System.Data.ConnectionState.Open) await conn.OpenAsync(ct);

            // 1. the table exists and can be read
            var cols = new List<string>();
            await using (var c = conn.CreateCommand())
            {
                c.CommandText = "SELECT name FROM [SECTION_78_NOTICE].sys.columns WHERE object_id = OBJECT_ID(@t) ORDER BY column_id";
                AddParam(c, "@t", table);
                await using var rd = await c.ExecuteReaderAsync(ct);
                while (await rd.ReadAsync(ct)) cols.Add(rd.GetString(0));
            }

            if (cols.Count == 0)
            {
                Add(r, "Week table", "The week table exists", "Fail", $"{name} was not found in SECTION_78_NOTICE. The import stored procedure did not create it.");
                return await SaveAsync(r, batch.BatchName, file?.SavedPath, ct);
            }
            Add(r, "Week table", "The week table exists", "Pass", $"{name} has {cols.Count} columns.");

            string? Col(params string[] alts)
            {
                static string N(string s) => s.Replace("_", "").Replace(" ", "").ToUpperInvariant();
                foreach (var a in alts)
                {
                    var hit = cols.FirstOrDefault(x => N(x) == N(a));
                    if (hit != null) return hit;
                }
                return null;
            }
            static string Q(string cn) => "[" + cn.Replace("]", "]]") + "]";
            static string Blank(string cn) => $"({Q(cn)} IS NULL OR LTRIM(RTRIM(CONVERT(nvarchar(4000), {Q(cn)}))) = N'')";

            // 2. every row of the file is in the table
            r.RawRows = await _db.ExtractRows.CountAsync(x => x.BatchId == batchId, ct);
            await using (var c = conn.CreateCommand())
            {
                c.CommandText = $"SELECT COUNT(*) FROM {table}";
                r.TableRows = Convert.ToInt32(await c.ExecuteScalarAsync(ct));
            }
            if (r.TableRows == r.RawRows)
                Add(r, "Week table", "Row count matches the extract", "Pass", $"{r.TableRows:N0} rows in the week table and {r.RawRows:N0} in the extract.");
            else
                Add(r, "Week table", "Row count matches the extract", "Fail", $"Week table has {r.TableRows:N0} rows but the extract has {r.RawRows:N0}.");

            // 3. the stored procedures that ran (IMPORT phase, newest result per step)
            var audit = await _db.CleaningStepAudits.AsNoTracking()
                .Where(x => x.BatchId == batchId && (x.StepName.StartsWith("IMPORT:") || x.StepName.StartsWith("SEND:")))
                .OrderByDescending(x => x.Id).Take(150).ToListAsync(ct);

            foreach (var g in audit.GroupBy(x => x.StepName).Select(g => g.First()).OrderBy(x => x.Id))
                r.Steps.Add(new DataQaStep
                {
                    Step = g.StepName[(g.StepName.IndexOf(':') + 1)..],
                    Success = g.Success,
                    Rows = g.RowsAffected,
                    Seconds = (g.DurationMs ?? 0) / 1000m,
                    Error = g.ErrorMessage,
                    FinishedAtUtc = g.FinishedAtUtc
                });

            if (r.Steps.Count == 0)
                Add(r, "Stored procedures", "Import cleaning ran", "Fail", "No import cleaning step was recorded for this batch. The stored procedures did not run.");
            else
            {
                var failed = r.Steps.Where(s => !s.Success).ToList();
                if (failed.Count > 0)
                    Add(r, "Stored procedures", "Every import step succeeded", "Fail", "Failed: " + string.Join(", ", failed.Select(f => f.Step)));
                else
                    Add(r, "Stored procedures", "Every import step succeeded", "Pass", $"{r.Steps.Count} step(s) ran: {string.Join(", ", r.Steps.Select(s => s.Step))}.");

                var expected = _config.GetSection("DataQa:ExpectedImportSteps").Get<string[]>() ?? Array.Empty<string>();
                var missing = expected.Where(e => !r.Steps.Any(s => s.Step.Equals(e, StringComparison.OrdinalIgnoreCase))).ToList();
                if (expected.Length > 0)
                    Add(r, "Stored procedures", "All expected steps are present",
                        missing.Count == 0 ? "Pass" : "Fail",
                        missing.Count == 0 ? "All expected steps were recorded." : "Not run: " + string.Join(", ", missing));
            }

            // 4. column population: one pass over the table
            var plan = new List<(string Label, string Level, string? Col)>();
            plan.AddRange(Required.Select(x => (x.Label, "Required", Col(x.Alts))));
            plan.AddRange(Expected.Select(x => (x.Label, "Expected", Col(x.Alts))));
            plan.AddRange(SendDay.Select(x => (x.Label, "SendDay", Col(x.Alts))));

            var present = plan.Where(p => p.Col != null).ToList();
            var filledCounts = new Dictionary<string, int>();
            if (present.Count > 0)
            {
                await using var c = conn.CreateCommand();
                c.CommandTimeout = 300;
                c.CommandText = "SELECT " + string.Join(", ", present.Select((p, i) =>
                    $"ISNULL(SUM(CASE WHEN {Blank(p.Col!)} THEN 0 ELSE 1 END), 0) AS c{i}")) + $" FROM {table}";
                await using var rd = await c.ExecuteReaderAsync(ct);
                if (await rd.ReadAsync(ct))
                    for (var i = 0; i < present.Count; i++) filledCounts[present[i].Label] = Convert.ToInt32(rd.GetValue(i));
            }

            foreach (var p in plan)
            {
                var col = new DataQaColumn { Column = p.Label, Level = p.Level, Exists = p.Col != null, Total = r.TableRows };
                if (p.Col == null)
                {
                    col.Status = p.Level == "Required" ? "Fail" : p.Level == "Expected" ? "Warn" : "Info";
                    col.Note = "Column is not in the week table";
                }
                else
                {
                    col.Filled = filledCounts.GetValueOrDefault(p.Label);
                    if (col.Blank == 0) col.Status = "Pass";
                    else col.Status = p.Level == "Required" ? "Fail" : p.Level == "Expected" ? "Warn" : "Info";
                    if (p.Level == "SendDay") col.Note = "Not every property has this";
                }
                r.Columns.Add(col);

                if (p.Level == "SendDay") continue;
                if (!col.Exists)
                    Add(r, "Key columns", $"{p.Label} column exists", col.Status, "The column is missing from the week table.");
                else
                    Add(r, "Key columns", $"{p.Label} is filled on every row", col.Status,
                        col.Blank == 0 ? $"All {col.Total:N0} rows are filled." : $"{col.Blank:N0} of {col.Total:N0} rows are blank ({col.Percent}% filled).");
            }

            // 4a. every row must be reachable: an e-mail address, or a postal address
            var cAddr = Col("ADDR1"); var cMail = Col("EMAIL_ADDR");
            if (cAddr != null || cMail != null)
            {
                var cond = string.Join(" AND ", new[] { cAddr, cMail }.Where(x => x != null).Select(x => Blank(x!)));
                await using var c = conn.CreateCommand();
                c.CommandText = $"SELECT COUNT(*) FROM {table} WHERE {cond}";
                var unreachable = Convert.ToInt32(await c.ExecuteScalarAsync(ct));
                Add(r, "Key columns", "Every row has an e-mail or a postal address", unreachable == 0 ? "Pass" : "Fail",
                    unreachable == 0 ? "Every row can be served."
                                     : $"{unreachable:N0} row(s) have no e-mail and no postal address. Check the SAP statements table used by the cleaning (the newest SAP_Statements_YYYY_MM).");
            }

            // 4b. township allocation: every town must have a verifier who is linked to a UserManagement user
            var tTown = Col("TOWN_NAME_DESC"); var tUser = Col("Username");
            if (tTown != null && tUser != null)
            {
                var townCount = await _townships.TownCountAsync(ct);
                if (townCount == 0)
                    Add(r, "Valuers", "Township list is imported", "Fail", "No township list has been imported. Import it on the Townships page, then clean again.");
                else
                {
                    var bad = new List<(string Town, int Rows)>();
                    await using (var c = conn.CreateCommand())
                    {
                        c.CommandText = $"SELECT LTRIM(RTRIM(ISNULL({Q(tTown)}, N''))), COUNT(*) FROM {table} WHERE {Blank(tUser)} GROUP BY LTRIM(RTRIM(ISNULL({Q(tTown)}, N''))) ORDER BY 2 DESC";
                        await using var rd = await c.ExecuteReaderAsync(ct);
                        while (await rd.ReadAsync(ct)) bad.Add((rd.GetString(0), rd.GetInt32(1)));
                    }

                    if (bad.Count == 0)
                        Add(r, "Valuers", "Every town has a verifier linked to a user", "Pass", $"All towns were allocated from the township list ({townCount:N0} townships in the list).");
                    else
                    {
                        var why = await _townships.ExplainAsync(bad.Select(b => b.Town), ct);
                        var lines = bad.Take(12).Select(b => $"{b.Town} ({b.Rows} row(s)): {(why.TryGetValue(b.Town, out var w) && w.Length > 0 ? w : "no user")}");
                        Add(r, "Valuers", "Every town has a verifier linked to a user", "Fail",
                            $"{bad.Count} town(s), {bad.Sum(b => b.Rows):N0} row(s) have no valuer. " + string.Join("; ", lines) + (bad.Count > 12 ? $"; and {bad.Count - 12} more." : ""));
                    }
                }
            }

            // 4c. Area Managers of the township table must exist in UserManagement (they do the QA later)
            try
            {
                var area = (await _townships.PeopleAsync(ct)).Where(p => p.Role == "Area Manager" && !p.Linked).ToList();
                if (await _townships.TownCountAsync(ct) > 0)
                    Add(r, "Valuers", "Area Managers are in UserManagement", area.Count == 0 ? "Pass" : "Warn",
                        area.Count == 0 ? "Every Area Manager in the township table matches a UserManagement user."
                                        : "Not found in UserManagement: " + string.Join(", ", area.Select(a => a.VerifierName)));
            }
            catch (Exception ex) { _log.LogWarning(ex, "Area Manager check skipped."); }

            // 5. SendNotices = Y, and nothing already decided
            var send = Col("SendNotices", "SEND_NOTICES", "SendNotice", "SEND_NOTICE", "SEND NOTICE?");
            if (send != null)
            {
                await using var c = conn.CreateCommand();
                c.CommandText = $"SELECT ISNULL(SUM(CASE WHEN LTRIM(RTRIM(CONVERT(nvarchar(50), {Q(send)}))) = N'Y' THEN 1 ELSE 0 END), 0) FROM {table}";
                var y = Convert.ToInt32(await c.ExecuteScalarAsync(ct));
                Add(r, "Key columns", "Some rows are marked SendNotices = Y", y > 0 ? "Pass" : "Warn",
                    y > 0 ? $"{y:N0} row(s) will be printed." : "No row is marked Y, so no notice would be printed.");
            }

            var dec = Col("Decision");
            if (dec != null)
            {
                await using var c = conn.CreateCommand();
                c.CommandText = $"SELECT ISNULL(SUM(CASE WHEN {Q(dec)} IN (N'Yes', N'No') THEN 1 ELSE 0 END), 0) FROM {table}";
                var decided = Convert.ToInt32(await c.ExecuteScalarAsync(ct));
                Add(r, "Key columns", "No row is decided before the valuers start", decided == 0 ? "Pass" : "Warn",
                    decided == 0 ? "Every row is Pending." : $"{decided:N0} row(s) already have Yes/No.");
            }

            // 6. sector / valuer / manager tie-out
            var sec = Col("SECTOR"); var user = Col("Username"); var key = Col("VALUATION_KEY");
            if (sec != null && user != null && key != null)
            {
                await using (var c = conn.CreateCommand())
                {
                    c.CommandText = $@"
SELECT ISNULL(NULLIF(LTRIM(RTRIM({Q(sec)})), N''), N'Unassigned'),
       COUNT(*), COUNT(DISTINCT {Q(key)}),
       COUNT(DISTINCT NULLIF(LTRIM(RTRIM({Q(user)})), N'')),
       ISNULL(SUM(CASE WHEN {Blank(user)} THEN 1 ELSE 0 END), 0)
FROM {table}
GROUP BY ISNULL(NULLIF(LTRIM(RTRIM({Q(sec)})), N''), N'Unassigned')
ORDER BY 1";
                    await using var rd = await c.ExecuteReaderAsync(ct);
                    while (await rd.ReadAsync(ct))
                        r.Sectors.Add(new DataQaSector
                        {
                            Sector = rd.GetString(0), Rows = rd.GetInt32(1), Properties = rd.GetInt32(2),
                            Valuers = rd.GetInt32(3), RowsWithoutValuer = rd.GetInt32(4)
                        });
                }

                var managers = await _db.SectorManagers.AsNoTracking().Where(m => m.IsActive).ToListAsync(ct);
                foreach (var s in r.Sectors)
                    s.Managers = managers.Count(m =>
                        (m.Sector ?? "").Trim() == "*" || string.Equals((m.Sector ?? "").Trim(), s.Sector, StringComparison.OrdinalIgnoreCase));

                var noMgr = r.Sectors.Where(s => s.Managers == 0).Select(s => s.Sector).ToList();
                Add(r, "Sectors", "Every sector has an active Sector Manager", noMgr.Count == 0 ? "Pass" : "Fail",
                    noMgr.Count == 0 ? $"{r.Sectors.Count} sector(s), each with at least one manager email."
                                     : "No active Sector Manager for: " + string.Join(", ", noMgr));

                var noVal = r.Sectors.Where(s => s.RowsWithoutValuer > 0).ToList();
                Add(r, "Sectors", "Every sector has valuers allocated", noVal.Count == 0 ? "Pass" : "Warn",
                    noVal.Count == 0 ? "Every row has a valuer."
                                     : string.Join("; ", noVal.Select(s => $"{s.Sector}: {s.RowsWithoutValuer:N0} row(s) without a valuer")));
            }

            return await SaveAsync(r, batch.BatchName, file?.SavedPath, ct);
        }

        // ── accept / read ─────────────────────────────────────────────────
        public async Task<DataQaResult> AcceptAsync(int batchId, string by, string reason, CancellationToken ct)
        {
            var r = await LatestAsync(batchId, ct) ?? throw new InvalidOperationException("Run the Data QA first.");
            if (r.Passed) return r;
            if (string.IsNullOrWhiteSpace(reason) || reason.Trim().Length < 10)
                throw new InvalidOperationException("Give a reason of at least 10 characters.");

            r.AcceptedBy = by;
            r.AcceptedAtUtc = DateTime.UtcNow;
            r.AcceptReason = reason.Trim();

            if (!string.IsNullOrWhiteSpace(r.PdfPath))
                try { File.WriteAllBytes(r.PdfPath, DataQaPdf.Build(r)); }
                catch (Exception ex) { _log.LogWarning(ex, "Could not rewrite the Data QA PDF."); }

            await ExecAsync(@"UPDATE dbo.DataQaRun SET AcceptedBy = @by, AcceptedAtUtc = SYSUTCDATETIME(), AcceptReason = @why, ResultJson = @json WHERE Id = @id",
                ct, ("@by", by), ("@why", r.AcceptReason), ("@json", JsonSerializer.Serialize(r)), ("@id", r.Id));
            return r;
        }

        public async Task<DataQaResult?> LatestAsync(int batchId, CancellationToken ct)
        {
            await EnsureTableAsync(ct);
            var conn = _db.Database.GetDbConnection();
            if (conn.State != System.Data.ConnectionState.Open) await conn.OpenAsync(ct);
            await using var c = conn.CreateCommand();
            c.CommandText = "SELECT TOP (1) Id, ResultJson, PdfPath, AcceptedBy, AcceptedAtUtc, AcceptReason FROM dbo.DataQaRun WHERE BatchId = @b ORDER BY Id DESC";
            AddParam(c, "@b", batchId);
            await using var rd = await c.ExecuteReaderAsync(ct);
            if (!await rd.ReadAsync(ct)) return null;

            var r = JsonSerializer.Deserialize<DataQaResult>(rd.GetString(1)) ?? new DataQaResult();
            r.Id = rd.GetInt32(0);
            r.PdfPath = rd.IsDBNull(2) ? null : rd.GetString(2);
            r.AcceptedBy = rd.IsDBNull(3) ? null : rd.GetString(3);
            r.AcceptedAtUtc = rd.IsDBNull(4) ? null : rd.GetDateTime(4);
            r.AcceptReason = rd.IsDBNull(5) ? null : rd.GetString(5);
            return r;
        }

        public async Task<bool> CanContinueAsync(int batchId, CancellationToken ct)
            => (await LatestAsync(batchId, ct))?.CanContinue == true;

        // ── save: PDF next to the extract + the result row ────────────────
        private async Task<DataQaResult> SaveAsync(DataQaResult r, string batchName, string? extractSavedPath, CancellationToken ct)
        {
            await EnsureTableAsync(ct);

            try
            {
                var dir = !string.IsNullOrWhiteSpace(extractSavedPath)
                    ? Path.GetDirectoryName(extractSavedPath)
                    : null;
                dir ??= _storage.ExtractsPath;
                Directory.CreateDirectory(dir);

                r.PdfPath = Path.Combine(dir, $"{batchName}_DataQA_{r.RanAtUtc:yyyyMMdd_HHmmss}.pdf");
                File.WriteAllBytes(r.PdfPath, DataQaPdf.Build(r));
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "Could not save the Data QA PDF for {Batch}.", batchName);
                r.PdfPath = null;
                Add(r, "Backup", "QA PDF saved next to the extract", "Fail", "The PDF could not be saved: " + ex.Message);
            }

            var conn = _db.Database.GetDbConnection();
            if (conn.State != System.Data.ConnectionState.Open) await conn.OpenAsync(ct);
            await using var c = conn.CreateCommand();
            c.CommandText = @"INSERT dbo.DataQaRun (BatchId, RanAtUtc, RanBy, Fails, Warnings, PdfPath, ResultJson)
                              OUTPUT INSERTED.Id VALUES (@b, @at, @by, @f, @w, @pdf, @json)";
            AddParam(c, "@b", r.BatchId); AddParam(c, "@at", r.RanAtUtc); AddParam(c, "@by", r.RanBy);
            AddParam(c, "@f", r.Fails); AddParam(c, "@w", r.Warnings);
            AddParam(c, "@pdf", (object?)r.PdfPath ?? DBNull.Value); AddParam(c, "@json", JsonSerializer.Serialize(r));
            r.Id = Convert.ToInt32(await c.ExecuteScalarAsync(ct));
            return r;
        }

        // ── helpers ───────────────────────────────────────────────────────
        private static void Add(DataQaResult r, string group, string name, string status, string detail)
            => r.Checks.Add(new DataQaCheck { Group = group, Name = name, Status = status, Detail = detail });

        private static void AddParam(System.Data.Common.DbCommand c, string n, object? v)
        {
            var p = c.CreateParameter(); p.ParameterName = n; p.Value = v ?? DBNull.Value; c.Parameters.Add(p);
        }

        private async Task ExecAsync(string sql, CancellationToken ct, params (string, object?)[] ps)
        {
            var conn = _db.Database.GetDbConnection();
            if (conn.State != System.Data.ConnectionState.Open) await conn.OpenAsync(ct);
            await using var c = conn.CreateCommand();
            c.CommandText = sql;
            foreach (var (n, v) in ps) AddParam(c, n, v);
            await c.ExecuteNonQueryAsync(ct);
        }

        private async Task EnsureTableAsync(CancellationToken ct)
            => await ExecAsync(@"
IF OBJECT_ID('dbo.DataQaRun', 'U') IS NULL
CREATE TABLE dbo.DataQaRun (
    Id            int IDENTITY(1,1) PRIMARY KEY,
    BatchId       int           NOT NULL,
    RanAtUtc      datetime2     NOT NULL,
    RanBy         nvarchar(128) NOT NULL,
    Fails         int           NOT NULL,
    Warnings      int           NOT NULL,
    PdfPath       nvarchar(1024) NULL,
    ResultJson    nvarchar(max) NOT NULL,
    AcceptedBy    nvarchar(128) NULL,
    AcceptedAtUtc datetime2     NULL,
    AcceptReason  nvarchar(1000) NULL
);", ct);
    }

    // ═════════════════════════════════════════════════════════════════════
    // PDF
    // ═════════════════════════════════════════════════════════════════════
    internal static class DataQaPdf
    {
        private const string Gold = "#e6b000";
        private static string Color(string status) => status switch
        {
            "Pass" => "#15803d", "Fail" => "#b91c1c", "Warn" => "#b45309", _ => "#6b7280"
        };
        private static string Label(string status) => status switch
        {
            "Pass" => "PASS", "Fail" => "FAIL", "Warn" => "WARNING", _ => "INFO"
        };

        private static IContainer Cell(IContainer c) =>
            c.BorderBottom(0.5f).BorderColor(Colors.Grey.Lighten2).PaddingVertical(3).PaddingHorizontal(4);
        private static IContainer Head(IContainer c) =>
            c.Background("#111827").PaddingVertical(3).PaddingHorizontal(4);

        public static byte[] Build(DataQaResult r)
        {
            var verdictColor = r.Passed ? "#15803d" : r.AcceptedBy != null ? "#b45309" : "#b91c1c";
            var verdict = r.Passed
                ? (r.Warnings > 0 ? $"PASSED with {r.Warnings} warning(s)" : "PASSED")
                : r.AcceptedBy != null ? $"{r.Fails} check(s) FAILED - accepted by {r.AcceptedBy}" : $"FAILED - {r.Fails} check(s) failed";

            return Document.Create(doc => doc.Page(page =>
            {
                page.Size(PageSizes.A4);
                page.Margin(28);
                page.DefaultTextStyle(t => t.FontFamily("Arial").FontSize(8.5f));

                page.Header().Column(h =>
                {
                    h.Item().Background(Gold).Padding(10).Row(row =>
                    {
                        row.RelativeItem().Text("Valuer Verification System").FontSize(14).SemiBold();
                        row.AutoItem().Text("Data QA checklist").FontSize(12).SemiBold();
                    });
                    h.Item().PaddingTop(8).Text($"{r.BatchName} - week table {r.WeekTable}").FontSize(10).SemiBold();
                });

                page.Content().PaddingVertical(8).Column(col =>
                {
                    col.Spacing(10);

                    col.Item().Background(verdictColor).Padding(8)
                        .Text(verdict).FontColor(Colors.White).FontSize(12).SemiBold();

                    col.Item().Table(t =>
                    {
                        t.ColumnsDefinition(c => { c.ConstantColumn(110); c.RelativeColumn(); c.ConstantColumn(110); c.RelativeColumn(); });
                        void Row(string a, string b, string c2, string d)
                        {
                            t.Cell().Element(Cell).Text(a).SemiBold(); t.Cell().Element(Cell).Text(b);
                            t.Cell().Element(Cell).Text(c2).SemiBold(); t.Cell().Element(Cell).Text(d);
                        }
                        Row("Extract file", r.Extract, "Extract week", r.Week);
                        Row("Rows in extract", r.RawRows.ToString("N0"), "Rows in week table", r.TableRows.ToString("N0"));
                        Row("Checked by", r.RanBy, "Checked at", r.RanAtUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm"));
                        Row("Checks passed", r.Passes.ToString(), "Failed / warnings", $"{r.Fails} / {r.Warnings}");
                    });

                    if (r.AcceptedBy != null)
                        col.Item().Border(1).BorderColor("#b45309").Padding(6).Column(a =>
                        {
                            a.Item().Text($"Failed checks accepted by {r.AcceptedBy} on {r.AcceptedAtUtc?.ToLocalTime():yyyy-MM-dd HH:mm}").SemiBold();
                            a.Item().Text("Reason: " + r.AcceptReason);
                        });

                    // 1. checks
                    col.Item().Text("1. Checks").FontSize(10).SemiBold();
                    col.Item().Table(t =>
                    {
                        t.ColumnsDefinition(c => { c.ConstantColumn(50); c.ConstantColumn(85); c.RelativeColumn(2); c.RelativeColumn(3); });
                        t.Header(h =>
                        {
                            foreach (var x in new[] { "Result", "Area", "Check", "Detail" })
                                h.Cell().Element(Head).Text(x).FontColor(Colors.White).SemiBold();
                        });
                        foreach (var k in r.Checks)
                        {
                            t.Cell().Element(Cell).Text(Label(k.Status)).FontColor(Color(k.Status)).SemiBold();
                            t.Cell().Element(Cell).Text(k.Group);
                            t.Cell().Element(Cell).Text(k.Name);
                            t.Cell().Element(Cell).Text(k.Detail);
                        }
                    });

                    // 2. stored procedures
                    col.Item().Text("2. Stored procedures that ran (import phase)").FontSize(10).SemiBold();
                    if (r.Steps.Count == 0)
                        col.Item().Text("No import step was recorded.").FontColor(Color("Fail"));
                    else
                        col.Item().Table(t =>
                        {
                            t.ColumnsDefinition(c => { c.RelativeColumn(2); c.ConstantColumn(55); c.ConstantColumn(60); c.ConstantColumn(55); c.RelativeColumn(2); });
                            t.Header(h =>
                            {
                                foreach (var x in new[] { "Step", "Result", "Rows", "Seconds", "Error" })
                                    h.Cell().Element(Head).Text(x).FontColor(Colors.White).SemiBold();
                            });
                            foreach (var s in r.Steps)
                            {
                                t.Cell().Element(Cell).Text(s.Step);
                                t.Cell().Element(Cell).Text(s.Success ? "Done" : "Failed").FontColor(Color(s.Success ? "Pass" : "Fail")).SemiBold();
                                t.Cell().Element(Cell).AlignRight().Text(s.Rows.ToString("N0"));
                                t.Cell().Element(Cell).AlignRight().Text(s.Seconds.ToString("0.0"));
                                t.Cell().Element(Cell).Text(s.Error ?? "");
                            }
                        });

                    // 3. column population
                    ColumnTable(col, "3. Key columns (must be filled before the valuers start and before the notices are sent)", r.Columns.Where(c => c.Level != "SendDay").ToList());
                    ColumnTable(col, "4. Other notice columns (for information)", r.Columns.Where(c => c.Level == "SendDay").ToList());

                    // 5. sectors
                    col.Item().Text("5. Sectors, valuers and managers").FontSize(10).SemiBold();
                    col.Item().Table(t =>
                    {
                        t.ColumnsDefinition(c => { c.RelativeColumn(2); c.ConstantColumn(55); c.ConstantColumn(65); c.ConstantColumn(50); c.ConstantColumn(80); c.ConstantColumn(55); });
                        t.Header(h =>
                        {
                            foreach (var x in new[] { "Sector", "Rows", "Properties", "Valuers", "Rows no valuer", "Managers" })
                                h.Cell().Element(Head).Text(x).FontColor(Colors.White).SemiBold();
                        });
                        foreach (var s in r.Sectors)
                        {
                            t.Cell().Element(Cell).Text(s.Sector);
                            t.Cell().Element(Cell).AlignRight().Text(s.Rows.ToString("N0"));
                            t.Cell().Element(Cell).AlignRight().Text(s.Properties.ToString("N0"));
                            t.Cell().Element(Cell).AlignRight().Text(s.Valuers.ToString("N0"));
                            t.Cell().Element(Cell).AlignRight().Text(s.RowsWithoutValuer.ToString("N0")).FontColor(Color(s.RowsWithoutValuer > 0 ? "Warn" : "Pass"));
                            t.Cell().Element(Cell).AlignRight().Text(s.Managers.ToString()).FontColor(Color(s.Managers == 0 ? "Fail" : "Pass"));
                        }
                    });
                });

                page.Footer().AlignCenter().Text(t =>
                {
                    t.DefaultTextStyle(x => x.FontSize(7.5f).FontColor(Colors.Grey.Darken1));
                    t.Span($"{r.BatchName} - Data QA - kept as a backup next to the extract - page ");
                    t.CurrentPageNumber(); t.Span(" of "); t.TotalPages();
                });
            })).GeneratePdf();
        }

        private static void ColumnTable(ColumnDescriptor col, string title, List<DataQaColumn> list)
        {
            col.Item().Text(title).FontSize(10).SemiBold();
            col.Item().Table(t =>
            {
                t.ColumnsDefinition(c => { c.RelativeColumn(2); c.ConstantColumn(60); c.ConstantColumn(60); c.ConstantColumn(60); c.ConstantColumn(50); c.RelativeColumn(2); });
                t.Header(h =>
                {
                    foreach (var x in new[] { "Column", "Needed", "Filled", "Blank", "% filled", "Note" })
                        h.Cell().Element(Head).Text(x).FontColor(Colors.White).SemiBold();
                });
                foreach (var c in list)
                {
                    t.Cell().Element(Cell).Text(c.Column).FontColor(Color(c.Status)).SemiBold();
                    t.Cell().Element(Cell).Text(c.Level == "Required" ? "Every row" : c.Level == "Expected" ? "Should be" : "Later");
                    t.Cell().Element(Cell).AlignRight().Text(c.Exists ? c.Filled.ToString("N0") : "-");
                    t.Cell().Element(Cell).AlignRight().Text(c.Exists ? c.Blank.ToString("N0") : "-");
                    t.Cell().Element(Cell).AlignRight().Text(c.Exists ? c.Percent.ToString("0.0") + "%" : "-");
                    t.Cell().Element(Cell).Text(c.Note);
                }
            });
        }
    }
}
