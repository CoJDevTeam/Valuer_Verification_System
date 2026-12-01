using Microsoft.AspNetCore.Mvc;
using Valuer_Verification_System.Infrastructure.Configuration.Filters;
using Valuer_Verification_System.Services.Roll;

namespace Valuer_Verification_System.Controllers
{
    /// <summary>
    /// Valuer: verify the properties of the open roll against the latest LIS.
    /// Yes puts the property into the roll table straight away. No QA step. Page key: RollVerify.
    /// </summary>
    public sealed class RollVerifyController : Controller
    {
        private readonly IRollVerificationService _svc;

        public RollVerifyController(IRollVerificationService svc) => _svc = svc;

        private string Me => (User.Identity?.Name ?? "UNKNOWN_VALUER").Trim();

        [RequirePageAccess("RollVerify")]
        [HttpGet("/Valuer/Roll")]
        public async Task<IActionResult> Index(string filter = "Pending", CancellationToken ct = default)
        {
            try
            {
                var vm = await _svc.LoadForValuerAsync(Me, filter, ct);
                return View(vm);   // null = no roll is open
            }
            catch (InvalidOperationException ex)
            {
                TempData["Error"] = ex.Message;
                return View((RollVerifyVm?)null);
            }
        }

        [RequirePageAccess("RollVerify")]
        [ValidateAntiForgeryToken]
        [HttpPost("/Valuer/Roll/Decide")]
        public async Task<IActionResult> Decide(int batchId, int rowId, string decision, string filter = "Pending", CancellationToken ct = default)
        {
            try
            {
                await _svc.DecideAsync(Me, batchId, rowId, decision, ct);
            }
            catch (InvalidOperationException ex) { TempData["Error"] = ex.Message; }
            catch (Microsoft.Data.SqlClient.SqlException ex) { TempData["Error"] = "The database refused it: " + ex.Message; }

            return Redirect("/Valuer/Roll?filter=" + Uri.EscapeDataString(filter ?? "Pending"));
        }
    }
}
