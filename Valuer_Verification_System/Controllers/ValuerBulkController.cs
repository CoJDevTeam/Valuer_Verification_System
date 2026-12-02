using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Valuer_Verification_System.Models.ViewModels;
using Valuer_Verification_System.Services.Valuer;
using Valuer_Verification_System.Services.Verifications;


namespace Valuer_Verification_System.Controllers
{
    [Authorize]
    [Route("Valuer/Bulk")]
    public sealed class ValuerBulkController : Controller
    {
        private readonly IValuerBulkVerificationService _bulk;
        private readonly IWeekRowStore _weekRows;

        public ValuerBulkController(IValuerBulkVerificationService bulk, IWeekRowStore weekRows)
        {
            _bulk = bulk;
            _weekRows = weekRows;
        }

        [HttpGet("Group/{rowId:int}")]
        public async Task<IActionResult> Group(int rowId, CancellationToken ct)
        {
            var username = GetUsername();
            var row = await _weekRows.GetRowAsync(rowId, username, ct);

            if (row is null || string.IsNullOrWhiteSpace(row.UnitKey))
            {
                TempData["Error"] = $"[Group] Row {rowId} not found for user '{username}' (row found: {(row is not null)}, unit key: '{row?.UnitKey}').";
                return Redirect("/Valuer/Inbox");
            }

            var vm = await _bulk.GetDetailsAsync(row.BatchId, row.UnitKey.Trim(), username, ct);
            if (vm is null)
            {
                TempData["Error"] = $"[Group] Row {rowId} found (batch {row.BatchId}, unit key '{row.UnitKey}') but no group rows loaded for user '{username}'.";
                return Redirect("/Valuer/Inbox");
            }

            return View("Details", vm);
        }

        [HttpGet("")]
        public async Task<IActionResult> Index(int? batchId, CancellationToken ct)
        {
            var username = GetUsername();

            var vm = await _bulk.GetInboxAsync(
                batchId,
                username,
                ct);

            return View(vm);
        }
        [HttpGet("Details")]
        public async Task<IActionResult> Details(
            int? batchId,
            string unitKey,
            CancellationToken ct)
        {
            var username = GetUsername();

            var vm = await _bulk.GetDetailsAsync(
                batchId ?? 0,
                unitKey,
                username,
                ct);

            if (vm is null)
            {
                TempData["Error"] = $"[Details] No rows for batch {batchId}, unit key '{unitKey}', user '{username}'.";
                return Redirect("/Valuer/Inbox");
            }

            return View(vm);
        }

        [HttpPost("VerifyAll")]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> VerifyAll(
            BulkVerifyRequestVm vm,
            CancellationToken ct)
        {
            var username = GetUsername();

            try
            {
                var count = await _bulk.VerifyAllCorrectAsync(
                    vm,
                    username,
                    ct);

                TempData["BulkSuccess"] =
                    $"Bulk verification completed. {count:N0} rows marked as correct.";
            }
            catch (Exception ex)
            {
                TempData["BulkError"] = ex.Message;
            }

            return RedirectToAction(nameof(Details), new
            {
                batchId = vm.BatchId,
                premiseId = vm.PremiseId,
                unitKey = vm.UnitKey
            });
        }

        private string GetUsername()
        {
            // Keep the full domain-qualified username (e.g. "JOBURG\10112533")
            // because ExtractRows.Username is stored in that format by the cleaning SP.
            // Stripping the domain caused every bulk query to return zero rows.
            // Same value the Inbox uses (User.Identity.Name), otherwise the group page finds no rows.
            return (
                User.Identity?.Name ??
                User.FindFirst("Username")?.Value ??
                ""
            ).Trim();
        }
    }
}