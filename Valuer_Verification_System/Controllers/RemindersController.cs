using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Valuer_Verification_System.Domain.Dates;
using Valuer_Verification_System.Infrastructure.Configuration;
using Valuer_Verification_System.Infrastructure.Configuration.Filters;
using Valuer_Verification_System.Models.SLA;
using Valuer_Verification_System.Services.Notifications;
using Valuer_Verification_System.Services.Qa;
using Valuer_Verification_System.Services.Valuer;

namespace Valuer_Verification_System.Controllers
{
    public sealed class ReminderBatchVm
    {
        public int Id;
        public string Name = "";
        public DateOnly Deadline;
        public DateOnly NoticeSendDate;
        public bool SignedOff;
        public bool NoticesSent;
        public List<ValuerProgress> Valuers = new();
    }

    public sealed class RemindersVm
    {
        public string Day = "";
        public string RunAfter = "";
        public bool Enabled;
        public List<ReminderBatchVm> Batches = new();
        public string? Msg;
        public bool MsgOk;
    }

    /// <summary>Data Team: see who still has to verify and send the Wednesday reminder now (the schedule sends it automatically).</summary>
    [RequirePageAccess("SendNotices")]
    public sealed class RemindersController : Controller
    {
        private readonly IWeekRowStore _weeks;
        private readonly IQaService _qa;
        private readonly INotificationReminderJob _job;
        private readonly ReminderSettings _cfg;

        public RemindersController(IWeekRowStore weeks, IQaService qa, INotificationReminderJob job, IOptions<ReminderSettings> cfg)
        {
            _weeks = weeks; _qa = qa; _job = job; _cfg = cfg.Value;
        }

        [HttpGet("/Reminders")]
        public async Task<IActionResult> Index(CancellationToken ct)
        {
            var vm = new RemindersVm { Day = _cfg.Day.ToString(), RunAfter = _cfg.RunAfter, Enabled = _cfg.Enabled };
            var today = SlaCalculator.GetTodayZa();

            foreach (var b in (await _weeks.ApprovedBatchesAsync(ct)).Where(x => x.WeekWindow.NoticeSendDate >= today.AddDays(-14)).Take(6))
            {
                var (signed, _, _) = await _qa.SignoffAsync(b.Id, ct);
                vm.Batches.Add(new ReminderBatchVm
                {
                    Id = b.Id,
                    Name = b.BatchName,
                    NoticeSendDate = b.WeekWindow.NoticeSendDate,
                    Deadline = VerificationDeadline.ForNoticeSendDate(b.WeekWindow.NoticeSendDate),
                    SignedOff = signed,
                    NoticesSent = b.NoticesSent,
                    Valuers = await _weeks.ProgressByValuerAsync(b.Id, ct)
                });
            }

            if (TempData["RemMsg"] is string m) { vm.Msg = m; vm.MsgOk = (TempData["RemOk"] as string) == "1"; }
            return View(vm);
        }

        [HttpPost("/Reminders/RunNow"), ValidateAntiForgeryToken]
        public async Task<IActionResult> RunNow(CancellationToken ct)
        {
            try
            {
                var r = await _job.RunAsync(manual: true, ct);
                TempData["RemMsg"] = r.Message + (r.Lines.Count > 0 ? " " + string.Join(" ", r.Lines) : "");
                TempData["RemOk"] = "1";
            }
            catch (Exception ex)
            {
                TempData["RemMsg"] = "The reminder could not be sent: " + ex.Message;
                TempData["RemOk"] = "0";
            }
            return RedirectToAction(nameof(Index));
        }
    }
}
