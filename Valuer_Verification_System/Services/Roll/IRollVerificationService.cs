using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Net;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using Valuer_Verification_System.Infrastructure.Configuration;
using Valuer_Verification_System.Infrastructure.Configuration.Email;
using Valuer_Verification_System.Infrastructure.Storage;
using Valuer_Verification_System.Models.Data;
using Microsoft.EntityFrameworkCore;
using Valuer_Verification_System.Data;
using Valuer_Verification_System.Services.Valuer;

namespace Valuer_Verification_System.Services.Roll
{
    // ───────────────────────── settings ─────────────────────────
    /// <summary>Optional appsettings section "RollVerification". Every value has a default.</summary>
    public sealed class RollVerificationSettings
    {
        public const string SectionName = "RollVerification";

        /// <summary>Database the roll tables are created in.</summary>
        public string RollDatabase { get; set; } = "SECTION_78_NOTICE";

        /// <summary>Database that holds the latest LIS_yyyy_MM_dd table.</summary>
        public string LisDatabase { get; set; } = "LIS";

        /// <summary>Database with GV_LIST and usp_GV_LIST_Register.</summary>
        public string ObjectionDatabase { get; set; } = "Objection";

        /// <summary>GV_LIST.Main_Roll for a Supp roll.</summary>
        public string MainRoll { get; set; } = "GV2023";
    }

    // ───────────────────────── models ─────────────────────────
    public sealed class RollWindowRow
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
        public string RollType { get; set; } = "Supp";
        public string ShortName { get; set; } = "";
        public string DisplayName { get; set; } = "";
        public string PostalTable { get; set; } = "";
        public DateOnly PeriodFrom { get; set; }
        public DateOnly PeriodTo { get; set; }
        public DateOnly OpenDate { get; set; }
        public DateOnly CloseDate { get; set; }
        public string Status { get; set; } = "Open";
        public long? GvListId { get; set; }
        public string CreatedBy { get; set; } = "";
        public DateTime CreatedAtUtc { get; set; }
        public DateTime? ClosedAtUtc { get; set; }

        public static DateOnly Today => DateOnly.FromDateTime(DateTime.Now);

        /// <summary>Valuers can verify: status Open and today is inside the open / close dates.</summary>
        public bool IsOpenNow => Status == "Open" && Today >= OpenDate && Today <= CloseDate;

        public string StateText =>
            Status == "Closed" ? "Closed"
            : Today < OpenDate ? "Opens " + OpenDate.ToString("dd MMM yyyy")
            : Today > CloseDate ? "Past close date"
            : "Open";
    }

    public sealed class RollOpenInput
    {
        public string RollName { get; set; } = "";
        public string RollType { get; set; } = "Supp";
        public DateOnly? PeriodFrom { get; set; }
        public DateOnly? PeriodTo { get; set; }
        public DateOnly? OpenDate { get; set; }
        public DateOnly? CloseDate { get; set; }
    }

    public sealed class RollOpenResult
    {
        public int Id { get; set; }
        public string Message { get; set; } = "";
    }

    public sealed class RollPropertyRow
    {
        public int BatchId { get; set; }
        public string BatchName { get; set; } = "";
        public int RowId { get; set; }
        public string PremiseId { get; set; } = "";
        public string ValuationKey { get; set; } = "";
        public string Sector { get; set; } = "";
        public string Description { get; set; } = "";
        public string Category { get; set; } = "";
        public string UnitType { get; set; } = "";
        public decimal? WeekMarketValue { get; set; }
        public string? Valuer { get; set; }

        /// <summary>Pending, Yes or No (the roll verification decision).</summary>
        public string Decision { get; set; } = "Pending";

        public bool InLis { get; set; }
        public string? LisType { get; set; }
        public string? LisTypeDesc { get; set; }
        public string? LisCategory { get; set; }
        public decimal? LisMarketValue { get; set; }
        public string? LisStatus { get; set; }

        public bool ValueDiffers => InLis && WeekMarketValue.HasValue && LisMarketValue.HasValue
                                    && WeekMarketValue.Value != LisMarketValue.Value;
    }

    public sealed class RollVerifyVm
    {
        public RollWindowRow Roll { get; set; } = null!;
        public string LisTable { get; set; } = "";
        public string Filter { get; set; } = "Pending";
        public int Total { get; set; }
        public int Pending { get; set; }
        public int Yes { get; set; }
        public int No { get; set; }
        public List<RollPropertyRow> Rows { get; set; } = new();
    }

    public sealed class RollSectorProgress
    {
        public string Sector { get; set; } = "";
        public int Total { get; set; }
        public int Pending { get; set; }
        public int Yes { get; set; }
        public int No { get; set; }
    }

    public sealed class RollDetailsVm
    {
        public RollWindowRow Roll { get; set; } = null!;
        public int Pool { get; set; }
        public int Pending { get; set; }
        public int Yes { get; set; }
        public int No { get; set; }
        public int RowsInRollTable { get; set; }
        public List<RollSectorProgress> Sectors { get; set; } = new();
    }

    // ───────────────────────── contract ─────────────────────────
    public interface IRollVerificationService
    {
        Task<List<RollWindowRow>> ListAsync(CancellationToken ct);
        Task<RollWindowRow?> GetAsync(int id, CancellationToken ct);

        /// <summary>The roll valuers can verify against right now (null = none open).</summary>
        Task<RollWindowRow?> GetOpenAsync(CancellationToken ct);

        Task<RollOpenResult> OpenAsync(RollOpenInput input, string user, CancellationToken ct);
        Task<RollVerifyVm?> LoadForValuerAsync(string valuer, string filter, CancellationToken ct);
        Task DecideAsync(string valuer, int batchId, int rowId, string decision, CancellationToken ct);
        Task<RollDetailsVm?> DetailsAsync(int id, CancellationToken ct);
        Task CloseAsync(int id, string user, CancellationToken ct);
        Task<(byte[] Bytes, string FileName)> ExtractCsvAsync(int id, CancellationToken ct);
    }

    // ───────────────────────── implementation ─────────────────────────
    public sealed class RollVerificationService : IRollVerificationService
    {
        private static readonly Regex SuppName = new(@"^Sup(\d{1,3})$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex GvName = new(@"^GV(\d{4})$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex LisName = new(@"^LIS_(\d{4})_(\d{2})_(\d{2})$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex SafeName = new(@"^[A-Za-z0-9_]+$", RegexOptions.Compiled);

        private static bool _schemaReady;

        private readonly string _cs;
        private readonly RollVerificationSettings _s;
        private readonly IWeekRowStore _weeks;
        private readonly IEmailService _email;
        private readonly VvsDbContext _db;
        private readonly IStorageService _storage;
        private readonly IAppMode _mode;
        private readonly Microsoft.Extensions.Options.IOptions<EmailSettings> _emailCfg;
        private readonly ILogger<RollVerificationService> _log;

        public RollVerificationService(
            IConfiguration config,
            IOptions<RollVerificationSettings> opt,
            IWeekRowStore weeks,
            IEmailService email,
            VvsDbContext db,
            IStorageService storage,
            IAppMode mode,
            IOptions<EmailSettings> emailCfg,
            ILogger<RollVerificationService> log)
        {
            _cs = config.GetConnectionString("Section78Notice")
                  ?? throw new InvalidOperationException("Connection string 'Section78Notice' is missing.");
            _s = opt.Value;
            _weeks = weeks;
            _email = email;
            _db = db;
            _storage = storage;
            _mode = mode;
            _emailCfg = emailCfg;
            _log = log;
        }

        // ═════════════════════ small helpers ═════════════════════
        private string Q(string db, string table)
        {
            if (!SafeName.IsMatch(db) || !SafeName.IsMatch(table))
                throw new InvalidOperationException("Invalid database or table name.");
            return $"[{db}].[dbo].[{table}]";
        }

        private async Task<SqlConnection> ConnectAsync(CancellationToken ct)
        {
            var c = new SqlConnection(_cs);
            await c.OpenAsync(ct);
            await EnsureSchemaAsync(c, ct);
            return c;
        }

        private static async Task EnsureSchemaAsync(SqlConnection c, CancellationToken ct)
        {
            if (_schemaReady) return;

            const string sql = @"
IF OBJECT_ID(N'dbo.VVS_Roll', N'U') IS NULL
CREATE TABLE dbo.VVS_Roll(
    Id            int IDENTITY(1,1) PRIMARY KEY,
    Name          varchar(30)  NOT NULL UNIQUE,
    RollType      varchar(10)  NOT NULL,
    ShortName     varchar(10)  NOT NULL,
    DisplayName   varchar(30)  NOT NULL,
    PostalTable   varchar(60)  NOT NULL,
    PeriodFrom    date         NOT NULL,
    PeriodTo      date         NOT NULL,
    OpenDate      date         NOT NULL,
    CloseDate     date         NOT NULL,
    Status        varchar(10)  NOT NULL CONSTRAINT DF_VVS_Roll_Status DEFAULT 'Open',
    GvListId      bigint       NULL,
    CreatedBy     varchar(128) NOT NULL,
    CreatedAtUtc  datetime2    NOT NULL CONSTRAINT DF_VVS_Roll_Created DEFAULT SYSUTCDATETIME(),
    ClosedAtUtc   datetime2    NULL,
    ClosedBy      varchar(128) NULL
);
IF OBJECT_ID(N'dbo.VVS_RollEntry', N'U') IS NULL
CREATE TABLE dbo.VVS_RollEntry(
    Id            int IDENTITY(1,1) PRIMARY KEY,
    RollId        int          NOT NULL,
    BatchId       int          NOT NULL,
    ExtractRowId  int          NOT NULL,
    PremiseId     varchar(255) NOT NULL,
    ValuationKey  varchar(64)  NULL,
    Decision      varchar(10)  NOT NULL,
    DecidedBy     varchar(128) NOT NULL,
    DecidedAtUtc  datetime2    NOT NULL CONSTRAINT DF_VVS_RollEntry_At DEFAULT SYSUTCDATETIME(),
    LisTable      varchar(40)  NULL,
    RowsInserted  int          NOT NULL CONSTRAINT DF_VVS_RollEntry_Rows DEFAULT 0,
    CONSTRAINT UQ_VVS_RollEntry UNIQUE (RollId, BatchId, ExtractRowId)
);";
            await using var cmd = new SqlCommand(sql, c);
            await cmd.ExecuteNonQueryAsync(ct);
            _schemaReady = true;
        }

        private static string Norm(string col) => col.Replace("_", "").Replace(" ", "").ToUpperInvariant();

        private static Dictionary<string, object?> ReadRow(SqlDataReader r)
        {
            var d = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < r.FieldCount; i++)
                d[Norm(r.GetName(i))] = r.IsDBNull(i) ? null : r.GetValue(i);
            return d;
        }

        private static string S(Dictionary<string, object?> d, params string[] keys)
        {
            foreach (var k in keys)
                if (d.TryGetValue(k, out var v) && v != null)
                {
                    var s = Convert.ToString(v, CultureInfo.InvariantCulture)?.Trim();
                    if (!string.IsNullOrEmpty(s)) return s!;
                }
            return "";
        }

        private static decimal? Dec(object? v)
        {
            if (v == null) return null;
            if (v is decimal m) return m;
            if (v is double db) return (decimal)db;
            if (v is float f) return (decimal)f;
            if (v is int or long or short) return Convert.ToDecimal(v, CultureInfo.InvariantCulture);
            var s = Convert.ToString(v, CultureInfo.InvariantCulture)?.Trim().Replace(" ", "").Replace(",", ".");
            return decimal.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var x) ? x : null;
        }

        private static RollWindowRow MapRoll(SqlDataReader r) => new()
        {
            Id = r.GetInt32(r.GetOrdinal("Id")),
            Name = r.GetString(r.GetOrdinal("Name")),
            RollType = r.GetString(r.GetOrdinal("RollType")),
            ShortName = r.GetString(r.GetOrdinal("ShortName")),
            DisplayName = r.GetString(r.GetOrdinal("DisplayName")),
            PostalTable = r.GetString(r.GetOrdinal("PostalTable")),
            PeriodFrom = DateOnly.FromDateTime(r.GetDateTime(r.GetOrdinal("PeriodFrom"))),
            PeriodTo = DateOnly.FromDateTime(r.GetDateTime(r.GetOrdinal("PeriodTo"))),
            OpenDate = DateOnly.FromDateTime(r.GetDateTime(r.GetOrdinal("OpenDate"))),
            CloseDate = DateOnly.FromDateTime(r.GetDateTime(r.GetOrdinal("CloseDate"))),
            Status = r.GetString(r.GetOrdinal("Status")),
            GvListId = r.IsDBNull(r.GetOrdinal("GvListId")) ? null : r.GetInt64(r.GetOrdinal("GvListId")),
            CreatedBy = r.GetString(r.GetOrdinal("CreatedBy")),
            CreatedAtUtc = r.GetDateTime(r.GetOrdinal("CreatedAtUtc")),
            ClosedAtUtc = r.IsDBNull(r.GetOrdinal("ClosedAtUtc")) ? null : r.GetDateTime(r.GetOrdinal("ClosedAtUtc"))
        };

        // ═════════════════════ roll list / get ═════════════════════
        public async Task<List<RollWindowRow>> ListAsync(CancellationToken ct)
        {
            await using var c = await ConnectAsync(ct);
            await using var cmd = new SqlCommand("SELECT * FROM dbo.VVS_Roll ORDER BY Id DESC", c);
            var list = new List<RollWindowRow>();
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) list.Add(MapRoll(r));
            return list;
        }

        public async Task<RollWindowRow?> GetAsync(int id, CancellationToken ct)
        {
            await using var c = await ConnectAsync(ct);
            await using var cmd = new SqlCommand("SELECT * FROM dbo.VVS_Roll WHERE Id = @id", c);
            cmd.Parameters.AddWithValue("@id", id);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            return await r.ReadAsync(ct) ? MapRoll(r) : null;
        }

        public async Task<RollWindowRow?> GetOpenAsync(CancellationToken ct)
        {
            var all = await ListAsync(ct);
            return all.FirstOrDefault(x => x.IsOpenNow);
        }

        // ═════════════════════ open a roll ═════════════════════
        public async Task<RollOpenResult> OpenAsync(RollOpenInput input, string user, CancellationToken ct)
        {
            var name = (input.RollName ?? "").Trim();
            var type = string.Equals(input.RollType, "GV", StringComparison.OrdinalIgnoreCase) ? "GV" : "Supp";

            string tableName, display, shortName, mainRoll;
            if (type == "Supp")
            {
                var m = SuppName.Match(name);
                if (!m.Success)
                    throw new InvalidOperationException("A Supplementary roll must be named like Sup5 (Sup followed by the number).");
                var n = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                tableName = "Sup" + n;
                display = "Supplementary Valuation Roll " + n;
                shortName = "SUPP" + n;
                mainRoll = _s.MainRoll;
            }
            else
            {
                var m = GvName.Match(name);
                if (!m.Success)
                    throw new InvalidOperationException("A General Valuation roll must be named like GV2028 (GV followed by the year).");
                var yyyy = m.Groups[1].Value;
                tableName = "GV" + yyyy;
                display = "General Valuation Roll " + yyyy;
                shortName = "GV" + yyyy.Substring(2);
                mainRoll = tableName;
            }

            if (display.Length > 30)
                throw new InvalidOperationException("The roll name is too long for GV_LIST (the Name column holds 30 characters).");

            if (input.PeriodFrom is null || input.PeriodTo is null || input.OpenDate is null || input.CloseDate is null)
                throw new InvalidOperationException("Fill in all four dates.");

            var pf = input.PeriodFrom.Value; var pt = input.PeriodTo.Value;
            var od = input.OpenDate.Value; var cd = input.CloseDate.Value;

            if (pf > pt) throw new InvalidOperationException("The period start date must be on or before the period end date.");
            if (od > cd) throw new InvalidOperationException("The roll open date must be on or before the close date.");
            if (cd < RollWindowRow.Today) throw new InvalidOperationException("The close date is already in the past.");

            var postal = tableName + "_Postal_Address";
            var rollTbl = Q(_s.RollDatabase, tableName);
            var postalTbl = Q(_s.RollDatabase, postal);

            long? gvId = null;
            int rollId;
            var gvWritten = false;

            await using (var c = await ConnectAsync(ct))
            {
                // another open roll over the same dates would make "the open roll" ambiguous
                await using (var chk = new SqlCommand(
                    "SELECT COUNT(*) FROM dbo.VVS_Roll WHERE Status = 'Open' AND OpenDate <= @cd AND CloseDate >= @od", c))
                {
                    chk.Parameters.AddWithValue("@od", od.ToDateTime(TimeOnly.MinValue));
                    chk.Parameters.AddWithValue("@cd", cd.ToDateTime(TimeOnly.MinValue));
                    if (Convert.ToInt32(await chk.ExecuteScalarAsync(ct)) > 0)
                        throw new InvalidOperationException("Another roll is already open in those dates. Close it first or change the dates.");
                }

                await using (var ex = new SqlCommand(
                    "SELECT CASE WHEN OBJECT_ID(@t, 'U') IS NULL AND OBJECT_ID(@p, 'U') IS NULL THEN 0 ELSE 1 END", c))
                {
                    ex.Parameters.AddWithValue("@t", rollTbl);
                    ex.Parameters.AddWithValue("@p", postalTbl);
                    if (Convert.ToInt32(await ex.ExecuteScalarAsync(ct)) == 1)
                        throw new InvalidOperationException($"The table {tableName} (or {postal}) already exists in {_s.RollDatabase}.");
                }

                await using var tx = (SqlTransaction)await c.BeginTransactionAsync(ct);
                try
                {
                    await Exec(c, tx, RollTableSql(rollTbl), ct);
                    await Exec(c, tx, PostalTableSql(postalTbl), ct);

                    // Register in Objection.dbo.GV_LIST (other apps, e.g. Genesis, read it).
                    // Only in Production: a test run must never write to the real list.
                    if (_mode.IsProduction)
                    {
                        await using var reg = new SqlCommand($"[{_s.ObjectionDatabase}].[dbo].[usp_GV_LIST_Register]", c, tx)
                        { CommandType = System.Data.CommandType.StoredProcedure };
                        reg.Parameters.AddWithValue("@Roll_Type", type);
                        reg.Parameters.AddWithValue("@Name", display);
                        reg.Parameters.AddWithValue("@Short", shortName);
                        reg.Parameters.AddWithValue("@Source", _s.RollDatabase);
                        reg.Parameters.AddWithValue("@Main_Roll", mainRoll);
                        reg.Parameters.AddWithValue("@Objection", true);
                        reg.Parameters.AddWithValue("@Appeal", true);
                        reg.Parameters.AddWithValue("@SAP_Address", postal);
                        reg.Parameters.AddWithValue("@Property_List", tableName);
                        var outId = new SqlParameter("@NewId", System.Data.SqlDbType.BigInt)
                        { Direction = System.Data.ParameterDirection.Output };
                        reg.Parameters.Add(outId);
                        await reg.ExecuteNonQueryAsync(ct);
                        gvId = outId.Value == DBNull.Value ? null : Convert.ToInt64(outId.Value, CultureInfo.InvariantCulture);
                        gvWritten = true;
                    }

                    await using var ins = new SqlCommand(@"
INSERT INTO dbo.VVS_Roll
 (Name, RollType, ShortName, DisplayName, PostalTable, PeriodFrom, PeriodTo, OpenDate, CloseDate, Status, GvListId, CreatedBy)
OUTPUT INSERTED.Id
VALUES (@n, @t, @s, @d, @p, @pf, @pt, @od, @cd, 'Open', @g, @u)", c, tx);
                    ins.Parameters.AddWithValue("@n", tableName);
                    ins.Parameters.AddWithValue("@t", type);
                    ins.Parameters.AddWithValue("@s", shortName);
                    ins.Parameters.AddWithValue("@d", display);
                    ins.Parameters.AddWithValue("@p", postal);
                    ins.Parameters.AddWithValue("@pf", pf.ToDateTime(TimeOnly.MinValue));
                    ins.Parameters.AddWithValue("@pt", pt.ToDateTime(TimeOnly.MinValue));
                    ins.Parameters.AddWithValue("@od", od.ToDateTime(TimeOnly.MinValue));
                    ins.Parameters.AddWithValue("@cd", cd.ToDateTime(TimeOnly.MinValue));
                    ins.Parameters.AddWithValue("@g", (object?)gvId ?? DBNull.Value);
                    ins.Parameters.AddWithValue("@u", user);
                    rollId = Convert.ToInt32(await ins.ExecuteScalarAsync(ct));

                    await tx.CommitAsync(ct);
                }
                catch
                {
                    try { await tx.RollbackAsync(ct); } catch { /* already rolled back by the server */ }
                    throw;
                }
            }

            var roll = (await GetAsync(rollId, ct))!;
            var msg = $"Roll {tableName} is open. Tables {tableName} and {postal} were created in {_s.RollDatabase}.";
            msg += gvWritten
                ? $" Registered in GV_LIST (ID {gvId})."
                : $" NOT written to GV_LIST because AppMode is {_mode.Label}. Switch to Production to register it.";

            try
            {
                var pool = await BuildPoolAsync(roll, null, ct);
                var sent = await SendOpenedEmailAsync(roll, pool.Count, ct);
                msg += sent;
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "Roll {Roll}: the Area Manager email failed.", tableName);
                msg += " The Area Manager email could not be sent: " + ex.Message;
            }

            return new RollOpenResult { Id = rollId, Message = msg };
        }

        private static async Task Exec(SqlConnection c, SqlTransaction tx, string sql, CancellationToken ct)
        {
            await using var cmd = new SqlCommand(sql, c, tx) { CommandTimeout = 120 };
            await cmd.ExecuteNonQueryAsync(ct);
        }

        private static string PostalTableSql(string table) => $@"
CREATE TABLE {table}(
    [PREMISE_ID]  varchar(255) NULL,
    [EMAIL_ADDR]  varchar(255) NULL,
    [ADDR1]       varchar(255) NULL,
    [ADDR2]       varchar(255) NULL,
    [ADDR3]       varchar(255) NULL,
    [ADDR4]       varchar(255) NULL,
    [ADDR5]       varchar(255) NULL
)";

        /// <summary>Same columns as Objection_Supp4.dbo.Sup4.</summary>
        private static string RollTableSql(string table) => $@"
CREATE TABLE {table}(
    [PREMISEID] [varchar](255) NULL,
    [Sector] [varchar](255) NULL,
    [PropertyDesc] [varchar](255) NULL,
    [TownNameDesc] [varchar](255) NULL,
    [Erf] [int] NULL,
    [Ptn] [int] NULL,
    [Re] [varchar](50) NULL,
    [PropertyId] [int] NULL,
    [SGID] [varchar](255) NULL,
    [StatusDescription] [varchar](255) NULL,
    [Area] [float] NULL,
    [UNITTYPE] [nvarchar](50) NULL,
    [SchemeNumber] [float] NULL,
    [SchemeYear] [float] NULL,
    [SchemeName] [nvarchar](255) NULL,
    [UNITNO] [int] NULL,
    [UNITKEY] [int] NULL,
    [UnitLegalArea] [float] NULL,
    [ZoneDescription] [varchar](255) NULL,
    [StreetKey] [float] NULL,
    [StreetNumber] [nvarchar](50) NULL,
    [StreetName] [varchar](255) NULL,
    [StreetType] [varchar](255) NULL,
    [StreetTypeName] [nvarchar](255) NULL,
    [ValuationRollKey] [int] NULL,
    [RollType] [nvarchar](255) NULL,
    [ValuationImplementationDate] [nvarchar](10) NULL,
    [ValuationRollEndDate] [date] NULL,
    [VALUATIONKEY] [int] NULL,
    [VALUATIONTYPE] [nvarchar](50) NULL,
    [ValuationTypeDescription] [nvarchar](255) NULL,
    [ValuationDate] [datetime2](7) NULL,
    [WefDate] [date] NULL,
    [ValuationStatus] [varchar](25) NULL,
    [CatDesc] [nvarchar](255) NULL,
    [RateableArea] [float] NULL,
    [MarketValue] [float] NULL,
    [OwnerName] [varchar](255) NULL,
    [TitleDeedNumber] [nvarchar](50) NULL,
    [RegistrationDate] [nvarchar](50) NULL,
    [PurchasedDate] [date] NULL,
    [PurchasedPrice] [float] NULL,
    [UnitRightsKey] [float] NULL,
    [RIGHTDESCRIPTION] [varchar](255) NULL,
    [ValuationSplitNumber] [int] NULL,
    [ValuationSplitIndicator] [nvarchar](255) NULL,
    [ValuationEndDate] [date] NULL,
    [Reason] [varchar](max) NULL,
    [TsOnlyName] [nvarchar](50) NULL,
    [LisStreetAddress] [nvarchar](255) NULL,
    [PropertyFrom] [nvarchar](50) NULL,
    [STAND_NO] [nvarchar](20) NULL,
    [STATUS_SUBTYPE] [float] NULL,
    [RIGHTS_PREMISE] [nvarchar](255) NULL,
    [RIGHTS_UNIT_TYPE] [nvarchar](255) NULL,
    [RIGHTS_PREMISE_SIZE] [varchar](255) NULL,
    [RIGHTS_STATUS] [int] NULL,
    [VALUATION_KEY2] [nvarchar](50) NULL,
    [CAT_CODE] [nvarchar](20) NULL,
    [EXTRACTION_DATE] [date] NULL,
    [CTE_NO] [int] NULL,
    [Prop_Right_IND] [char](1) NULL,
    [Email_Sent] [nvarchar](10) NULL,
    [AdditionalNotes] [varchar](255) NULL,
    [Id] [int] IDENTITY(1,1) NOT NULL,
    [Batch_Name] [nvarchar](50) NULL,
    [Batch_Date] [datetime] NULL,
    [Section49_Email_Sent] [varchar](10) NULL,
    [Section49_Email_Sent_date] [datetime] NULL
)";

        // ═════════════════════ Area Manager email ═════════════════════
        private async Task<string> SendOpenedEmailAsync(RollWindowRow roll, int properties, CancellationToken ct)
        {
            var to = await _db.SectorManagers.AsNoTracking().Where(x => x.IsActive).Select(x => x.Email).ToListAsync(ct);
            to = to.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (to.Count == 0) return " No active Area Manager email was found, so no email was sent.";

            var lis = "";
            try { lis = await ResolveLisTableAsync(ct); } catch { lis = "the latest LIS"; }

            var baseUrl = (_emailCfg.Value.AppBaseUrl ?? "").TrimEnd('/');
            Func<string?, string?> enc = WebUtility.HtmlEncode;

            var text = $@"Good day,

The {roll.DisplayName} ({roll.Name}) is now open for verification.

Your valuers must verify their properties against the latest LIS ({lis}).
Verification window: {roll.OpenDate:dd MMM yyyy} to {roll.CloseDate:dd MMM yyyy}
Properties to verify: {properties}

On {roll.CloseDate:dd MMM yyyy} the full roll extract is pulled. Properties not verified by then go to the next roll.

Regards,
Valuer Verification System";

            var html = $@"<p>Good day,</p>
<p>The <strong>{enc(roll.DisplayName)}</strong> ({enc(roll.Name)}) is now <strong>open</strong> for verification.</p>
<p>Your valuers must verify their properties against the latest LIS (<strong>{enc(lis)}</strong>).</p>
<p><strong>Verification window:</strong> {roll.OpenDate:dd MMM yyyy} to {roll.CloseDate:dd MMM yyyy}<br/>
<strong>Properties to verify:</strong> {properties}</p>
<p>On {roll.CloseDate:dd MMM yyyy} the full roll extract is pulled. Properties not verified by then go to the next roll.</p>
{(baseUrl.Length > 0 ? $"<p><a href=\"{enc(baseUrl)}/Valuer/Roll\">Open Roll Verification</a></p>" : "")}
<p>Regards,<br/>Valuer Verification System</p>";

            var req = new EmailRequest
            {
                To = to,
                Subject = $"{roll.DisplayName} is open for verification",
                BodyText = text,
                BodyHtml = html
            };

            var path = _storage.GetNoticeEmailPath("Roll_" + roll.Name, "RollOpened_" + DateTime.Now.ToString("yyyyMMdd_HHmmss"));
            var res = await _email.SendAndArchiveAsync(req, path, ct);

            return res.Sent
                ? $" Email sent to {to.Count} Area Manager(s) (delivered to: {res.FinalTo})."
                : " The Area Manager email was not sent: " + (res.Error ?? "unknown reason");
        }

        // ═════════════════════ LIS ═════════════════════
        private async Task<string> ResolveLisTableAsync(CancellationToken ct)
        {
            if (!SafeName.IsMatch(_s.LisDatabase)) throw new InvalidOperationException("Invalid LIS database name.");

            await using var c = new SqlConnection(_cs);
            await c.OpenAsync(ct);
            await using var cmd = new SqlCommand(
                $"SELECT name FROM [{_s.LisDatabase}].sys.tables WHERE name LIKE 'LIS[_]____[_]__[_]__'", c);

            string? best = null; var bestDate = DateOnly.MinValue;
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                var n = r.GetString(0);
                var m = LisName.Match(n);
                if (!m.Success) continue;
                if (!DateOnly.TryParseExact($"{m.Groups[1].Value}-{m.Groups[2].Value}-{m.Groups[3].Value}", "yyyy-MM-dd",
                        CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) continue;
                if (d > bestDate) { bestDate = d; best = n; }
            }

            return best ?? throw new InvalidOperationException(
                $"No LIS table found in {_s.LisDatabase}. Expected a table like LIS_2026_11_27.");
        }

        private async Task FillLisAsync(List<RollPropertyRow> rows, string lisTable, CancellationToken ct)
        {
            var premises = rows.Select(x => x.PremiseId).Where(x => x.Length > 0).Distinct().ToList();
            if (premises.Count == 0) return;

            var lis = Q(_s.LisDatabase, lisTable);
            var found = new Dictionary<string, Dictionary<string, object?>>(StringComparer.OrdinalIgnoreCase);

            await using var c = new SqlConnection(_cs);
            await c.OpenAsync(ct);

            foreach (var chunk in premises.Chunk(500))
            {
                await using var cmd = new SqlCommand { Connection = c, CommandTimeout = 120 };
                var names = new List<string>();
                for (var i = 0; i < chunk.Length; i++)
                {
                    names.Add("@p" + i);
                    cmd.Parameters.Add(new SqlParameter("@p" + i, System.Data.SqlDbType.VarChar, 255) { Value = chunk[i] });
                }

                cmd.CommandText = $@"
SELECT [Premise ID], [Valuation Key], [Valuation Type], [Valuation Type Description],
       [CAT Description], [Market Value], [Property Status Description]
FROM {lis}
WHERE [Premise ID] IN ({string.Join(",", names)})
ORDER BY [Premise ID], [Valuation Key] DESC";

                await using var r = await cmd.ExecuteReaderAsync(ct);
                while (await r.ReadAsync(ct))
                {
                    var d = ReadRow(r);
                    var key = S(d, "PREMISEID");
                    if (key.Length > 0 && !found.ContainsKey(key)) found[key] = d;
                }
            }

            foreach (var row in rows)
            {
                if (!found.TryGetValue(row.PremiseId, out var d)) continue;
                row.InLis = true;
                row.LisType = S(d, "VALUATIONTYPE");
                row.LisTypeDesc = S(d, "VALUATIONTYPEDESCRIPTION");
                row.LisCategory = S(d, "CATDESCRIPTION");
                row.LisMarketValue = Dec(d.GetValueOrDefault("MARKETVALUE"));
                row.LisStatus = S(d, "PROPERTYSTATUSDESCRIPTION");
            }
        }

        // ═════════════════════ the properties of a roll ═════════════════════
        /// <summary>
        /// Properties a roll can verify: rows the valuers marked Yes in the week tables, decided from the start
        /// of the first roll up to the roll's period end, that are not already on an earlier roll
        /// (verified after a roll closed = they carry to the next roll) and were not answered No on an earlier roll.
        /// </summary>
        private async Task<List<RollPropertyRow>> BuildPoolAsync(RollWindowRow roll, string? valuer, CancellationToken ct)
        {
            DateOnly fromDate;
            var entries = new List<(int RollId, int BatchId, int RowId, string Premise, string Decision, string By)>();

            await using (var c = await ConnectAsync(ct))
            {
                await using (var f = new SqlCommand("SELECT MIN(PeriodFrom) FROM dbo.VVS_Roll WHERE Id <= @id", c))
                {
                    f.Parameters.AddWithValue("@id", roll.Id);
                    var v = await f.ExecuteScalarAsync(ct);
                    fromDate = v == null || v == DBNull.Value ? roll.PeriodFrom : DateOnly.FromDateTime((DateTime)v);
                    if (roll.PeriodFrom < fromDate) fromDate = roll.PeriodFrom;
                }

                await using var e = new SqlCommand(
                    "SELECT RollId, BatchId, ExtractRowId, PremiseId, Decision, DecidedBy FROM dbo.VVS_RollEntry", c);
                await using var er = await e.ExecuteReaderAsync(ct);
                while (await er.ReadAsync(ct))
                    entries.Add((er.GetInt32(0), er.GetInt32(1), er.GetInt32(2), er.GetString(3), er.GetString(4), er.GetString(5)));
            }

            var onEarlierRoll = new HashSet<string>(
                entries.Where(x => x.RollId != roll.Id && (x.Decision == "Yes" || x.Decision == "No"))
                       .Select(x => x.Premise), StringComparer.OrdinalIgnoreCase);

            var mine = entries.Where(x => x.RollId == roll.Id)
                              .ToDictionary(x => (x.BatchId, x.RowId), x => x);

            var fromUtc = fromDate.ToDateTime(TimeOnly.MinValue);
            var toExcl = roll.PeriodTo.AddDays(1).ToDateTime(TimeOnly.MinValue);

            var result = new List<RollPropertyRow>();
            var batches = await _weeks.ApprovedBatchesAsync(ct);

            await using var conn = new SqlConnection(_cs);
            await conn.OpenAsync(ct);

            foreach (var b in batches)
            {
                var name = b.CleanWeekTableName ?? "";
                if (!SafeName.IsMatch(name)) continue;
                var table = Q(_s.RollDatabase, name);

                var hasDev = false;
                await using (var chk = new SqlCommand("SELECT CASE WHEN COL_LENGTH(@t, 'DevAllocatedTo') IS NULL THEN 0 ELSE 1 END", conn))
                {
                    chk.Parameters.AddWithValue("@t", table);
                    hasDev = Convert.ToInt32(await chk.ExecuteScalarAsync(ct)) == 1;
                }

                var eff = hasDev
                    ? "ISNULL(NULLIF(LTRIM(RTRIM([DevAllocatedTo])), ''), LTRIM(RTRIM([Username])))"
                    : "LTRIM(RTRIM([Username]))";

                var sql = $@"SELECT *, {eff} AS [EffValuerX] FROM {table}
WHERE [Decision] = 'Yes' AND [DecisionAtUtc] >= @from AND [DecisionAtUtc] < @to";
                if (valuer != null) sql += $" AND {eff} = @v";

                await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 120 };
                cmd.Parameters.AddWithValue("@from", fromUtc);
                cmd.Parameters.AddWithValue("@to", toExcl);
                if (valuer != null) cmd.Parameters.AddWithValue("@v", valuer);

                await using var r = await cmd.ExecuteReaderAsync(ct);
                while (await r.ReadAsync(ct))
                {
                    var d = ReadRow(r);
                    var premise = S(d, "PREMISEID");
                    if (premise.Length == 0) continue;

                    var rowId = d.TryGetValue("EXTRACTROWID", out var idv) && idv != null
                        ? Convert.ToInt32(idv, CultureInfo.InvariantCulture) : 0;
                    if (rowId == 0) continue;

                    var decision = "Pending";
                    if (mine.TryGetValue((b.Id, rowId), out var en)) decision = en.Decision;
                    else if (onEarlierRoll.Contains(premise)) continue;

                    result.Add(new RollPropertyRow
                    {
                        BatchId = b.Id,
                        BatchName = b.BatchName,
                        RowId = rowId,
                        PremiseId = premise,
                        ValuationKey = S(d, "VALUATIONKEY"),
                        Sector = S(d, "SECTOR"),
                        Description = S(d, "PROPERTYDESCRIPTION", "PROPERTYDESC"),
                        Category = S(d, "CATDESC", "CATEGORY"),
                        UnitType = S(d, "UNITTYPE"),
                        WeekMarketValue = Dec(d.GetValueOrDefault("MARKETVALUE")),
                        Valuer = S(d, "EFFVALUERX"),
                        Decision = decision
                    });
                }
            }

            return result.OrderBy(x => x.Sector).ThenBy(x => x.Description).ThenBy(x => x.RowId).ToList();
        }

        public async Task<RollVerifyVm?> LoadForValuerAsync(string valuer, string filter, CancellationToken ct)
        {
            var roll = await GetOpenAsync(ct);
            if (roll == null) return null;

            valuer = (valuer ?? "").Trim();
            var all = await BuildPoolAsync(roll, valuer, ct);

            var vm = new RollVerifyVm
            {
                Roll = roll,
                Filter = filter is "Yes" or "No" or "All" ? filter : "Pending",
                Total = all.Count,
                Pending = all.Count(x => x.Decision == "Pending"),
                Yes = all.Count(x => x.Decision == "Yes"),
                No = all.Count(x => x.Decision == "No")
            };

            vm.LisTable = await ResolveLisTableAsync(ct);

            var shown = vm.Filter == "All" ? all : all.Where(x => x.Decision == vm.Filter).ToList();
            shown = shown.Take(500).ToList();
            await FillLisAsync(shown, vm.LisTable, ct);
            vm.Rows = shown;
            return vm;
        }

        // ═════════════════════ the valuer's Yes / No ═════════════════════
        public async Task DecideAsync(string valuer, int batchId, int rowId, string decision, CancellationToken ct)
        {
            valuer = (valuer ?? "").Trim();
            if (decision is not ("Yes" or "No" or "Pending"))
                throw new InvalidOperationException("Invalid decision.");

            var roll = await GetOpenAsync(ct)
                ?? throw new InvalidOperationException("No roll is open, so nothing can be verified now.");

            // the row must belong to this valuer and be in this roll's properties
            var pool = await BuildPoolAsync(roll, valuer, ct);
            var row = pool.FirstOrDefault(x => x.BatchId == batchId && x.RowId == rowId)
                ?? throw new InvalidOperationException("That property is not in your list for this roll.");

            var lisTable = await ResolveLisTableAsync(ct);
            var rollTbl = Q(_s.RollDatabase, roll.Name);
            var lis = Q(_s.LisDatabase, lisTable);

            await using var c = await ConnectAsync(ct);
            await using var tx = (SqlTransaction)await c.BeginTransactionAsync(ct);
            try
            {
                var inserted = 0;

                if (decision == "Yes")
                {
                    await using var ins = new SqlCommand(InsertFromLisSql(rollTbl, lis), c, tx) { CommandTimeout = 120 };
                    ins.Parameters.Add(new SqlParameter("@p", System.Data.SqlDbType.VarChar, 255) { Value = row.PremiseId });
                    ins.Parameters.AddWithValue("@roll", roll.Name);
                    inserted = await ins.ExecuteNonQueryAsync(ct);

                    if (inserted == 0)
                    {
                        // nothing new: fine if this property is already in the roll, an error if LIS does not have it
                        await using var have = new SqlCommand($"SELECT COUNT(*) FROM {rollTbl} WHERE [PREMISEID] = @p", c, tx);
                        have.Parameters.AddWithValue("@p", row.PremiseId);
                        if (Convert.ToInt32(await have.ExecuteScalarAsync(ct)) == 0)
                            throw new InvalidOperationException(
                                $"Premise {row.PremiseId} is not in {lisTable}, so it cannot be put on the roll.");
                    }
                }

                if (decision == "Pending")
                {
                    await using var del = new SqlCommand(
                        "DELETE FROM dbo.VVS_RollEntry WHERE RollId = @r AND BatchId = @b AND ExtractRowId = @x", c, tx);
                    del.Parameters.AddWithValue("@r", roll.Id);
                    del.Parameters.AddWithValue("@b", batchId);
                    del.Parameters.AddWithValue("@x", rowId);
                    await del.ExecuteNonQueryAsync(ct);
                }
                else
                {
                    await using var up = new SqlCommand(@"
MERGE dbo.VVS_RollEntry AS t
USING (SELECT @r AS RollId, @b AS BatchId, @x AS ExtractRowId) AS s
   ON t.RollId = s.RollId AND t.BatchId = s.BatchId AND t.ExtractRowId = s.ExtractRowId
WHEN MATCHED THEN UPDATE SET Decision = @d, DecidedBy = @u, DecidedAtUtc = SYSUTCDATETIME(),
                             LisTable = @l, RowsInserted = RowsInserted + @n
WHEN NOT MATCHED THEN INSERT (RollId, BatchId, ExtractRowId, PremiseId, ValuationKey, Decision, DecidedBy, LisTable, RowsInserted)
                      VALUES (@r, @b, @x, @p, @k, @d, @u, @l, @n);", c, tx);
                    up.Parameters.AddWithValue("@r", roll.Id);
                    up.Parameters.AddWithValue("@b", batchId);
                    up.Parameters.AddWithValue("@x", rowId);
                    up.Parameters.AddWithValue("@p", row.PremiseId);
                    up.Parameters.AddWithValue("@k", (object?)row.ValuationKey ?? DBNull.Value);
                    up.Parameters.AddWithValue("@d", decision);
                    up.Parameters.AddWithValue("@u", valuer);
                    up.Parameters.AddWithValue("@l", lisTable);
                    up.Parameters.AddWithValue("@n", inserted);
                    await up.ExecuteNonQueryAsync(ct);
                }

                // Not Yes any more (No or undo): take the property out of the roll unless another
                // line of the same premise is still Yes.
                if (decision != "Yes")
                {
                    await using var del = new SqlCommand($@"
IF NOT EXISTS (SELECT 1 FROM dbo.VVS_RollEntry WHERE RollId = @r AND PremiseId = @p AND Decision = 'Yes')
    DELETE FROM {rollTbl} WHERE [PREMISEID] = @p AND [Batch_Name] = @roll;", c, tx);
                    del.Parameters.AddWithValue("@r", roll.Id);
                    del.Parameters.AddWithValue("@p", row.PremiseId);
                    del.Parameters.AddWithValue("@roll", roll.Name);
                    await del.ExecuteNonQueryAsync(ct);
                }

                await tx.CommitAsync(ct);
            }
            catch
            {
                try { await tx.RollbackAsync(ct); } catch { /* already rolled back */ }
                throw;
            }
        }

        private static string InsertFromLisSql(string roll, string lis) => $@"
INSERT INTO {roll}
 ([PREMISEID],[Sector],[PropertyDesc],[TownNameDesc],[Erf],[Ptn],[Re],[PropertyId],[SGID],[StatusDescription],[Area],
  [UNITTYPE],[SchemeNumber],[SchemeYear],[SchemeName],[UNITNO],[UNITKEY],[UnitLegalArea],[ZoneDescription],
  [StreetKey],[StreetNumber],[StreetName],[StreetType],[StreetTypeName],[ValuationRollKey],[RollType],
  [ValuationImplementationDate],[ValuationRollEndDate],[VALUATIONKEY],[VALUATIONTYPE],[ValuationTypeDescription],
  [ValuationDate],[WefDate],[ValuationStatus],[CatDesc],[RateableArea],[MarketValue],[OwnerName],[TitleDeedNumber],
  [RegistrationDate],[PurchasedDate],[PurchasedPrice],[UnitRightsKey],[RIGHTDESCRIPTION],[ValuationSplitNumber],
  [ValuationSplitIndicator],[ValuationEndDate],[Reason],[AdditionalNotes],[CAT_CODE],[EXTRACTION_DATE],
  [Batch_Name],[Batch_Date])
SELECT
  CONVERT(varchar(255), l.[Premise ID]),
  CONVERT(varchar(255), l.[Sector]),
  CONVERT(varchar(255), l.[PROPERTY_DESC]),
  CONVERT(varchar(255), l.[Town Name Description]),
  TRY_CONVERT(int, l.[Erf]),
  TRY_CONVERT(int, l.[PTN]),
  CONVERT(varchar(50), l.[RE]),
  TRY_CONVERT(int, l.[Property ID]),
  CONVERT(varchar(255), l.[SG ID]),
  CONVERT(varchar(255), l.[Property Status Description]),
  TRY_CONVERT(float, l.[Property Area Sqmt]),
  CONVERT(nvarchar(50), l.[Unit Type]),
  TRY_CONVERT(float, l.[Scheme Number]),
  TRY_CONVERT(float, l.[Scheme Year]),
  CONVERT(nvarchar(255), l.[Scheme Name]),
  TRY_CONVERT(int, l.[Unit Number]),
  TRY_CONVERT(int, l.[Unit Key]),
  TRY_CONVERT(float, l.[Unit Legal Area]),
  CONVERT(varchar(255), l.[Zone Description]),
  TRY_CONVERT(float, l.[Street Key]),
  CONVERT(nvarchar(50), l.[Street Number]),
  CONVERT(varchar(255), l.[Street Name]),
  CONVERT(varchar(255), l.[Street Type]),
  CONVERT(nvarchar(255), l.[Street Type Name]),
  TRY_CONVERT(int, l.[Valuation Roll Key]),
  CONVERT(nvarchar(255), l.[Roll Type]),
  LEFT(CONVERT(nvarchar(30), l.[Valuation Implementation Date]), 10),
  TRY_CONVERT(date, l.[Valuation Roll End Date]),
  TRY_CONVERT(int, l.[Valuation Key]),
  CONVERT(nvarchar(50), l.[Valuation Type]),
  CONVERT(nvarchar(255), l.[Valuation Type Description]),
  TRY_CONVERT(datetime2(7), l.[Valuation Date (Captured Date)]),
  TRY_CONVERT(date, l.[Valuation Effective Date (Wef Date)]),
  CONVERT(varchar(25), l.[Valuation Status]),
  CONVERT(nvarchar(255), l.[CAT Description]),
  TRY_CONVERT(float, l.[Rateable Area]),
  TRY_CONVERT(float, l.[Market Value]),
  CONVERT(varchar(255), l.[Owner Name]),
  CONVERT(nvarchar(50), l.[Title Deed Number]),
  CONVERT(nvarchar(50), l.[Registration Date]),
  TRY_CONVERT(date, l.[Purchased Date]),
  TRY_CONVERT(float, l.[Purchased Price]),
  TRY_CONVERT(float, l.[Unit Rights Key]),
  CONVERT(varchar(255), l.[Right Description]),
  TRY_CONVERT(int, l.[Valuation Split Number]),
  CONVERT(nvarchar(255), l.[Valuation Split Indicator]),
  TRY_CONVERT(date, l.[Valuation End Date]),
  CONVERT(varchar(max), l.[Reason]),
  CONVERT(varchar(255), l.[Additional Notes]),
  CONVERT(nvarchar(20), l.[CAT Code]),
  CAST(GETDATE() AS date),
  @roll,
  GETDATE()
FROM {lis} l
WHERE l.[Premise ID] = @p
  AND NOT EXISTS (SELECT 1 FROM {roll} r
                  WHERE r.[PREMISEID] = @p
                    AND ISNULL(r.[VALUATIONKEY], -1) = ISNULL(TRY_CONVERT(int, l.[Valuation Key]), -1));";

        // ═════════════════════ Data Team: details, close, extract ═════════════════════
        public async Task<RollDetailsVm?> DetailsAsync(int id, CancellationToken ct)
        {
            var roll = await GetAsync(id, ct);
            if (roll == null) return null;

            var pool = await BuildPoolAsync(roll, null, ct);

            int inTable;
            await using (var c = await ConnectAsync(ct))
            await using (var cmd = new SqlCommand($"SELECT COUNT(*) FROM {Q(_s.RollDatabase, roll.Name)}", c))
                inTable = Convert.ToInt32(await cmd.ExecuteScalarAsync(ct));

            return new RollDetailsVm
            {
                Roll = roll,
                Pool = pool.Count,
                Pending = pool.Count(x => x.Decision == "Pending"),
                Yes = pool.Count(x => x.Decision == "Yes"),
                No = pool.Count(x => x.Decision == "No"),
                RowsInRollTable = inTable,
                Sectors = pool.GroupBy(x => string.IsNullOrWhiteSpace(x.Sector) ? "(no sector)" : x.Sector)
                    .OrderBy(g => g.Key)
                    .Select(g => new RollSectorProgress
                    {
                        Sector = g.Key,
                        Total = g.Count(),
                        Pending = g.Count(x => x.Decision == "Pending"),
                        Yes = g.Count(x => x.Decision == "Yes"),
                        No = g.Count(x => x.Decision == "No")
                    }).ToList()
            };
        }

        public async Task CloseAsync(int id, string user, CancellationToken ct)
        {
            await using var c = await ConnectAsync(ct);
            await using var cmd = new SqlCommand(
                "UPDATE dbo.VVS_Roll SET Status = 'Closed', ClosedAtUtc = SYSUTCDATETIME(), ClosedBy = @u WHERE Id = @id AND Status = 'Open'", c);
            cmd.Parameters.AddWithValue("@id", id);
            cmd.Parameters.AddWithValue("@u", user);
            if (await cmd.ExecuteNonQueryAsync(ct) == 0)
                throw new InvalidOperationException("That roll is not open.");
        }

        public async Task<(byte[] Bytes, string FileName)> ExtractCsvAsync(int id, CancellationToken ct)
        {
            var roll = await GetAsync(id, ct) ?? throw new InvalidOperationException("Roll not found.");
            if (roll.IsOpenNow)
                throw new InvalidOperationException("The roll is still open. Close it (or wait for the close date) before pulling the extract.");

            await using var c = await ConnectAsync(ct);
            await using var cmd = new SqlCommand(
                $"SELECT * FROM {Q(_s.RollDatabase, roll.Name)} ORDER BY [Sector], [PropertyDesc], [Id]", c)
            { CommandTimeout = 300 };

            var sb = new StringBuilder();
            await using var r = await cmd.ExecuteReaderAsync(ct);

            for (var i = 0; i < r.FieldCount; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append(Csv(r.GetName(i)));
            }
            sb.AppendLine();

            while (await r.ReadAsync(ct))
            {
                for (var i = 0; i < r.FieldCount; i++)
                {
                    if (i > 0) sb.Append(',');
                    if (r.IsDBNull(i)) continue;
                    var v = r.GetValue(i);
                    sb.Append(Csv(v switch
                    {
                        DateTime dt => dt.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
                        _ => Convert.ToString(v) ?? ""
                    }));
                }
                sb.AppendLine();
            }

            var bytes = new UTF8Encoding(true).GetBytes(sb.ToString());
            return (bytes, $"{roll.Name}_roll_extract_{DateTime.Now:yyyyMMdd}.csv");
        }

        private static string Csv(string s)
            => s.IndexOfAny(new[] { ',', '"', '\r', '\n' }) >= 0 ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;
    }
}
