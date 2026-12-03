using Valuer_Verification_System.Services.Permissions;
using Microsoft.AspNetCore.Mvc;
using Valuer_Verification_System.Infrastructure.Configuration.Filters;
using Valuer_Verification_System.Services.Roll;

namespace Valuer_Verification_System.Controllers
{
    /// <summary>
    /// Data Team: open a roll (name, dates), watch the verification, close it and pull the full-roll extract.
    /// Page key: RollOpen.
    /// </summary>
    public sealed class RollWindowController : Controller
    {
        private readonly IRollVerificationService _svc;

        public RollWindowController(IRollVerificationService svc) => _svc = svc;

        private string Me => User.FullName() is { Length: > 0 } n ? n : "unknown";

        [RequirePageAccess("RollOpen")]
        [HttpGet("/Rolls")]
        public async Task<IActionResult> Index(CancellationToken ct)
            => View(await _svc.ListAsync(ct));

        [RequirePageAccess("RollOpen")]
        [ValidateAntiForgeryToken]
        [HttpPost("/Rolls/Open")]
        public async Task<IActionResult> Open(RollOpenInput input, CancellationToken ct)
        {
            try
            {
                var res = await _svc.OpenAsync(input, Me, ct);
                TempData["Success"] = res.Message;
                return Redirect($"/Rolls/{res.Id}");
            }
            catch (InvalidOperationException ex)
            {
                TempData["Error"] = ex.Message;
                return Redirect("/Rolls");
            }
            catch (Microsoft.Data.SqlClient.SqlException ex)
            {
                TempData["Error"] = "The database refused it: " + ex.Message;
                return Redirect("/Rolls");
            }
        }

        [RequirePageAccess("RollOpen")]
        [HttpGet("/Rolls/{id:int}")]
        public async Task<IActionResult> Details(int id, CancellationToken ct)
        {
            var vm = await _svc.DetailsAsync(id, ct);
            return vm == null ? NotFound() : View(vm);
        }

        [RequirePageAccess("RollOpen")]
        [ValidateAntiForgeryToken]
        [HttpPost("/Rolls/{id:int}/Close")]
        public async Task<IActionResult> Close(int id, CancellationToken ct)
        {
            try
            {
                await _svc.CloseAsync(id, Me, ct);
                TempData["Success"] = "The roll is closed. Valuers can no longer verify. You can now pull the extract.";
            }
            catch (InvalidOperationException ex) { TempData["Error"] = ex.Message; }
            return Redirect($"/Rolls/{id}");
        }

        [RequirePageAccess("RollOpen")]
        [HttpGet("/Rolls/{id:int}/Extract")]
        public async Task<IActionResult> Extract(int id, CancellationToken ct)
        {
            try
            {
                var (bytes, name) = await _svc.ExtractCsvAsync(id, ct);
                return File(bytes, "text/csv", name);
            }
            catch (InvalidOperationException ex)
            {
                TempData["Error"] = ex.Message;
                return Redirect($"/Rolls/{id}");
            }
        }
    }
}
