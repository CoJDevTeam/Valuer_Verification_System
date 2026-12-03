using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Valuer_Verification_System.Data;
using Valuer_Verification_System.Infrastructure.Configuration.Filters;
using Valuer_Verification_System.Models.Data;
using Valuer_Verification_System.Services.Notice;

namespace Valuer_Verification_System.Controllers
{
    public sealed class TownshipBatchVm
    {
        public int Id;
        public string Name = "";
        public string WeekTable = "";
    }

    public sealed class TownshipsVm
    {
        public int Towns;
        public List<VerifierLink> Verifiers = new();
        public List<UmUser> Users = new();
        public List<TownshipBatchVm> Batches = new();
        public string? Msg;
        public bool MsgOk;
    }

    /// <summary>
    /// Data Team: the township list decides who verifies which properties.
    /// Each person on the list is linked to their UserManagement user (by full name, or picked by hand).
    /// </summary>
    [RequirePageAccess("SendNotices")]
    public sealed class TownshipsController : Controller
    {
        private readonly ITownshipAllocationService _svc;
        private readonly VvsDbContext _db;

        public TownshipsController(ITownshipAllocationService svc, VvsDbContext db)
        {
            _svc = svc; _db = db;
        }

        [HttpGet("/Townships")]
        public async Task<IActionResult> Index(CancellationToken ct)
        {
            var vm = new TownshipsVm
            {
                Towns = await _svc.TownCountAsync(ct),
                Verifiers = await _svc.VerifiersAsync(ct),
                Users = (await _svc.ActiveUsersAsync(ct)).OrderBy(u => u.FullName).ToList(),
                Msg = TempData["TownMsg"] as string,
                MsgOk = (TempData["TownOk"] as string) == "1"
            };

            vm.Batches = await _db.Batches.AsNoTracking()
                .Where(b => b.CleanWeekTableName != null && b.CleanWeekTableName != "" && b.Status != BatchStatus.Sent && b.Status != BatchStatus.Cancelled)
                .OrderByDescending(b => b.Id).Take(8)
                .Select(b => new TownshipBatchVm { Id = b.Id, Name = b.BatchName, WeekTable = b.CleanWeekTableName! })
                .ToListAsync(ct);

            return View(vm);
        }

        [HttpPost("/Townships/Import")]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Import(IFormFile? file, CancellationToken ct)
        {
            if (file is null || file.Length == 0)
                return Done(false, "Choose the township list (.xlsx) first.");
            if (!file.FileName.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase))
                return Done(false, "The township list must be an .xlsx file.");

            try
            {
                await using var s = file.OpenReadStream();
                var r = await _svc.ImportAsync(s, User.Identity?.Name ?? "data-team", ct);
                return Done(true, r.Message);
            }
            catch (Exception ex) { return Done(false, "Import failed: " + ex.Message); }
        }

        [HttpPost("/Townships/Link")]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Link(string verifierName, string username, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(verifierName) || string.IsNullOrWhiteSpace(username))
                return Done(false, "Pick a user first.");
            await _svc.LinkAsync(verifierName, username, User.Identity?.Name ?? "data-team", ct);
            return Done(true, $"{verifierName} is linked. Apply it to the batch below so the valuer is set.");
        }

        [HttpPost("/Townships/Unlink")]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Unlink(string verifierName, CancellationToken ct)
        {
            await _svc.UnlinkAsync(verifierName, ct);
            return Done(true, $"The manual link of {verifierName} was removed.");
        }

        [HttpPost("/Townships/Apply/{batchId:int}")]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Apply(int batchId, CancellationToken ct)
        {
            var b = await _db.Batches.AsNoTracking().FirstOrDefaultAsync(x => x.Id == batchId, ct);
            if (b is null || string.IsNullOrWhiteSpace(b.CleanWeekTableName))
                return Done(false, "That batch has no week table.");
            try
            {
                var r = await _svc.ApplyToWeekTableAsync(b.CleanWeekTableName!, ct);
                return Done(r.ListImported, $"{b.BatchName}: {r.Message} Run the Data QA again on the Clean page.");
            }
            catch (Exception ex) { return Done(false, "Could not apply: " + ex.Message); }
        }

        private IActionResult Done(bool ok, string msg)
        {
            TempData["TownMsg"] = msg;
            TempData["TownOk"] = ok ? "1" : "0";
            return Redirect("/Townships");
        }
    }
}
