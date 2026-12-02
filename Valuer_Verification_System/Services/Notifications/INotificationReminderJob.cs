using System.Net;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Valuer_Verification_System.Data;
using Valuer_Verification_System.Domain.Dates;
using Valuer_Verification_System.Infrastructure.Configuration;
using Valuer_Verification_System.Infrastructure.Configuration.Email;
using Valuer_Verification_System.Models.Data;
using Valuer_Verification_System.Models.SLA;
using Valuer_Verification_System.Services.Qa;
using Valuer_Verification_System.Services.Valuer;

namespace Valuer_Verification_System.Services.Notifications;

public sealed class ReminderRunResult
{
    public bool Ran { get; set; }
    public string Message { get; set; } = "";
    public int Batches { get; set; }
    public int ValuersReminded { get; set; }
    public int ValuerEmailsSent { get; set; }
    public int ValuersWithoutEmail { get; set; }
    public int DataTeamEmailsSent { get; set; }
    public List<string> Lines { get; } = new();
}

public interface INotificationReminderJob
{
    /// <summary>
    /// manual = false: the scheduled run. Does nothing unless today is the reminder day (Wednesday) and it is enabled.
    /// manual = true : "send now" from the Data Team page. Ignores the weekday and always sends.
    /// </summary>
    Task<ReminderRunResult> RunAsync(bool manual, CancellationToken ct);
}

/// <summary>
/// Wednesday reminder.
///   Valuers  : every valuer who still has Pending properties gets an in-app notification AND an email
///              telling them to finish by end of business (17:00) that Wednesday.
///   Data Team: one email per active batch with each valuer's progress, so they can do the Wednesday check
///              before the notices go out on Friday.
/// Counts come from the week table (the working table). A batch that is signed off, already sent, or whose
/// notice date is long past is left alone. Each reminder is written once per day (dedup key), so an
/// application restart can never send the same email twice.
/// </summary>
public sealed class NotificationReminderJob : INotificationReminderJob
{
    private readonly VvsDbContext _db;
    private readonly INotificationService _notif;
    private readonly IWeekRowStore _weeks;
    private readonly IQaService _qa;
    private readonly IEmailService _email;
    private readonly EmailSettings _emailCfg;
    private readonly ReminderSettings _cfg;
    private readonly ILogger<NotificationReminderJob> _logger;

    public NotificationReminderJob(
        VvsDbContext db,
        INotificationService notif,
        IWeekRowStore weeks,
        IQaService qa,
        IEmailService email,
        IOptions<EmailSettings> emailCfg,
        IOptions<ReminderSettings> cfg,
        ILogger<NotificationReminderJob> logger)
    {
        _db = db; _notif = notif; _weeks = weeks; _qa = qa; _email = email;
        _emailCfg = emailCfg.Value; _cfg = cfg.Value; _logger = logger;
    }

    public async Task<ReminderRunResult> RunAsync(bool manual, CancellationToken ct)
    {
        var res = new ReminderRunResult();
        var today = SlaCalculator.GetTodayZa();

        if (!manual)
        {
            if (!_cfg.Enabled) { res.Message = "Reminders are switched off (Reminders:Enabled)."; return res; }
            if (today.DayOfWeek != _cfg.Day) { res.Message = $"Today is not the reminder day ({_cfg.Day})."; return res; }
        }

        // a manual run always sends; its key carries the time so the daily dedup does not block it
        var dayKey = today.ToString("yyyyMMdd") + (manual ? "_m" + DateTime.UtcNow.ToString("HHmmss") : "");

        var batches = await ActiveBatchesAsync(today, ct);
        res.Batches = batches.Count;
        if (batches.Count == 0)
        {
            res.Ran = true;
            res.Message = "No active batch to remind about (none approved and still open).";
            _logger.LogInformation("Reminder job: {Msg}", res.Message);
            return res;
        }

        foreach (var b in batches)
        {
            var deadline = VerificationDeadline.ForNoticeSendDate(b.WeekWindow.NoticeSendDate);
            var progress = await _weeks.ProgressByValuerAsync(b.Id, ct);

            // ── valuers ────────────────────────────────────────────────
            foreach (var p in progress.Where(x => x.Pending > 0 && x.Username.Length > 0))
            {
                var created = await _notif.TryCreateAsync(new Notification
                {
                    Audience = NotificationAudience.Valuer,
                    TargetKey = p.Username,
                    Type = NotificationType.ReminderPending,
                    DedupKey = $"ValuerPending_{p.Username}_{b.Id}_{dayKey}",
                    Title = deadline < today
                        ? "Verification overdue"
                        : $"Verification due by {VerificationDeadline.EndOfBusiness:HH\\:mm} {(deadline == today ? "today" : VerificationDeadline.Short(deadline))}",
                    Message = $"{b.BatchName}: you still have {p.PendingProperties} pending propert{(p.PendingProperties == 1 ? "y" : "ies")} " +
                              $"to verify. Please complete them by end of business, {VerificationDeadline.Describe(deadline)}.",
                    ActionUrl = "/Valuer/Inbox?filter=Pending"
                }, ct);

                if (created == 0) continue;           // already reminded today

                res.ValuersReminded++;

                var to = string.IsNullOrWhiteSpace(p.Email) ? await LookupEmailAsync(p.Username, ct) : p.Email;
                if (string.IsNullOrWhiteSpace(to))
                {
                    res.ValuersWithoutEmail++;
                    res.Lines.Add($"{b.BatchName}: {p.Username} has no email address - in-app reminder only.");
                    continue;
                }

                if (await SendValuerEmailAsync(b, p, to.Trim(), deadline, today, dayKey, ct)) res.ValuerEmailsSent++;
            }

            // ── data team ──────────────────────────────────────────────
            var dt = await _notif.TryCreateAsync(new Notification
            {
                Audience = NotificationAudience.DataTeam,
                TargetKey = "DataTeam",
                Type = NotificationType.BatchAtRisk,
                DedupKey = $"DataTeamCheck_{b.Id}_{dayKey}",
                Title = $"Wednesday check: {b.BatchName}",
                Message = $"{progress.Sum(x => x.PendingProperties)} propert(ies) still pending in {b.BatchName}. Deadline {VerificationDeadline.Describe(deadline)}.",
                ActionUrl = "/Notices/Send"
            }, ct);

            if (dt != 0 && await SendDataTeamEmailAsync(b, progress, deadline, today, dayKey, ct))
                res.DataTeamEmailsSent++;
        }

        res.Ran = true;
        res.Message = $"{res.ValuersReminded} valuer(s) reminded ({res.ValuerEmailsSent} email(s)), " +
                      $"{res.DataTeamEmailsSent} Data Team email(s), {res.ValuersWithoutEmail} valuer(s) without an email address.";
        _logger.LogInformation("Reminder job: {Msg}", res.Message);
        return res;
    }

    // ── which batches are still open ──────────────────────────────────
    private async Task<List<Batch>> ActiveBatchesAsync(DateOnly today, CancellationToken ct)
    {
        var result = new List<Batch>();
        foreach (var b in await _weeks.ApprovedBatchesAsync(ct))
        {
            if (b.NoticesSent) continue;                                               // notices already out
            if (b.WeekWindow.NoticeSendDate < today.AddDays(-14)) continue;            // old batch
            var (signed, _, _) = await _qa.SignoffAsync(b.Id, ct);
            if (signed) continue;                                                      // Senior Manager has signed off
            result.Add(b);
        }
        return result;
    }

    private async Task<string?> LookupEmailAsync(string username, CancellationToken ct)
    {
        try
        {
            return (await _db.Database
                .SqlQueryRaw<string>("SELECT TOP (1) EmailAddress AS [Value] FROM [UserManagement].[dbo].[Users] WHERE Username = {0} AND EmailAddress IS NOT NULL", username)
                .ToListAsync(ct)).FirstOrDefault();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not look up the email of {User}.", username);
            return null;
        }
    }

    // ── emails ────────────────────────────────────────────────────────
    private async Task<bool> SendValuerEmailAsync(
        Batch b, ValuerProgress p, string to, DateOnly deadline, DateOnly today, string dayKey, CancellationToken ct)
    {
        var overdue = deadline < today;
        var when = overdue ? "overdue" : deadline == today ? "today" : VerificationDeadline.Short(deadline);
        var heading = overdue
            ? "Your verification is overdue"
            : deadline == today
                ? $"Please complete your verification by {VerificationDeadline.EndOfBusiness:HH\\:mm} today"
                : $"Please complete your verification by {VerificationDeadline.EndOfBusiness:HH\\:mm} on {VerificationDeadline.Short(deadline)}";

        var inbox = $"{_emailCfg.AppBaseUrl.TrimEnd('/')}/Valuer/Inbox?filter=Pending";
        var name = string.IsNullOrWhiteSpace(p.ValuerName) ? p.Username : p.ValuerName;

        var rows =
            Row("Batch", b.BatchName) +
            Row("Extract week", $"{b.WeekWindow.WeekStart:yyyy-MM-dd} to {b.WeekWindow.WeekEnd:yyyy-MM-dd}") +
            Row("Verification deadline", VerificationDeadline.Describe(deadline), highlight: true) +
            Row("Notices go to owners on", $"{b.WeekWindow.NoticeSendDate:dddd, yyyy-MM-dd}") +
            Row("Properties still pending", $"{p.PendingProperties:N0} of {p.Properties:N0}", highlight: true) +
            Row("Verified Yes / No", $"{p.Yes:N0} / {p.No:N0} (rows)");

        var body = $@"
<p style='font-size:14px;color:#333;line-height:1.6;'>Hello {H(name)},</p>
<p style='font-size:14px;color:#333;line-height:1.6;'>
  You still have <b>{p.PendingProperties:N0}</b> propert{(p.PendingProperties == 1 ? "y" : "ies")} to verify for <b>{H(b.BatchName)}</b>.
  Verification must be finished by end of business, <b>{H(VerificationDeadline.Describe(deadline))}</b>, so the Data Team can check
  the week and the notices can go out on Friday. Properties left Pending are not sent.
</p>
<table width='100%' cellpadding='0' cellspacing='0' style='border-collapse:collapse;margin:18px 0;background:#fafafa;border:1px solid #eee;'>{rows}</table>
{Button(inbox, "Open my pending verifications")}";

        var subject = $"[VeriApp] Reminder: complete verification by {VerificationDeadline.EndOfBusiness:HH\\:mm} {when} - {b.BatchName}";
        var text = $"{heading}\n\nBatch: {b.BatchName}\nDeadline: {VerificationDeadline.Describe(deadline)}\n" +
                   $"Properties still pending: {p.PendingProperties} of {p.Properties}\n\nOpen your inbox: {inbox}\n";

        return await SendAsync(b, EmailKind.VerificationReminder, new List<string> { to }, new List<string>(),
            subject, Layout(heading, body), text, $"{b.BatchName}_reminder_{Safe(p.Username)}_{dayKey}", ct);
    }

    private async Task<bool> SendDataTeamEmailAsync(
        Batch b, List<ValuerProgress> progress, DateOnly deadline, DateOnly today, string dayKey, CancellationToken ct)
    {
        var to = _cfg.DataTeamEmails.Where(e => !string.IsNullOrWhiteSpace(e)).Select(e => e.Trim()).ToList();
        var cc = new List<string>();
        if (to.Count == 0)
        {
            if (!string.IsNullOrWhiteSpace(_emailCfg.ProjectManagerEmail)) to.Add(_emailCfg.ProjectManagerEmail.Trim());
            if (!string.IsNullOrWhiteSpace(_emailCfg.NoticeQaManagerEmail)) cc.Add(_emailCfg.NoticeQaManagerEmail.Trim());
        }
        if (to.Count == 0) return false;

        var totalProps = progress.Sum(x => x.Properties);       // a property counted per valuer; fine for a progress view
        var pendingProps = progress.Sum(x => x.PendingProperties);
        var done = totalProps - pendingProps;
        var pct = totalProps == 0 ? 100 : (int)Math.Round(100.0 * done / totalProps);
        var unallocated = progress.Where(x => x.Username.Length == 0).Sum(x => x.Total);

        var lines = new StringBuilder();
        foreach (var p in progress.OrderByDescending(x => x.PendingProperties).ThenBy(x => x.Sector).ThenBy(x => x.ValuerName))
        {
            var ok = p.Pending == 0 && p.Username.Length > 0;
            var name = p.Username.Length == 0 ? "No valuer allocated" : (string.IsNullOrWhiteSpace(p.ValuerName) ? p.Username : p.ValuerName);
            lines.Append($@"
<tr>
  <td style='padding:8px;border-bottom:1px solid #eee;'>{H(name)}</td>
  <td style='padding:8px;border-bottom:1px solid #eee;'>{H(p.Sector)}</td>
  <td style='padding:8px;border-bottom:1px solid #eee;text-align:right;'>{p.Properties:N0}</td>
  <td style='padding:8px;border-bottom:1px solid #eee;text-align:right;'>{p.Yes:N0}</td>
  <td style='padding:8px;border-bottom:1px solid #eee;text-align:right;'>{p.No:N0}</td>
  <td style='padding:8px;border-bottom:1px solid #eee;text-align:right;font-weight:700;color:{(ok ? "#16a34a" : "#b91c1c")};'>{p.PendingProperties:N0}</td>
  <td style='padding:8px;border-bottom:1px solid #eee;'>{(ok ? "Done" : "Outstanding")}</td>
</tr>");
        }

        var link = $"{_emailCfg.AppBaseUrl.TrimEnd('/')}/Notices/Send?batchId={b.Id}";
        var headline = pendingProps == 0
            ? "Every valuer has finished verifying"
            : $"{pendingProps:N0} propert{(pendingProps == 1 ? "y is" : "ies are")} still pending";

        var body = $@"
<p style='font-size:14px;color:#333;line-height:1.6;'>
  Wednesday verification check for <b>{H(b.BatchName)}</b>. Valuers were reminded to finish by end of business,
  <b>{H(VerificationDeadline.Describe(deadline))}</b>. Please confirm that every valuer has verified and that the week
  data is complete before the notices are sent on {b.WeekWindow.NoticeSendDate:dddd, yyyy-MM-dd}.
</p>
<table width='100%' cellpadding='0' cellspacing='0' style='border-collapse:collapse;margin:18px 0;background:#fafafa;border:1px solid #eee;'>
  {Row("Batch", b.BatchName)}
  {Row("Extract week", $"{b.WeekWindow.WeekStart:yyyy-MM-dd} to {b.WeekWindow.WeekEnd:yyyy-MM-dd}")}
  {Row("Verification deadline", VerificationDeadline.Describe(deadline), highlight: true)}
  {Row("Progress", $"{done:N0} of {totalProps:N0} verified ({pct}%)", highlight: true)}
  {Row("Still pending", $"{pendingProps:N0}")}
  {(unallocated > 0 ? Row("Rows with no valuer", $"{unallocated:N0} - allocate these before sending") : "")}
</table>
<h3 style='margin:20px 0 10px;color:#111;'>Valuer progress</h3>
<table width='100%' cellpadding='0' cellspacing='0' style='border-collapse:collapse;border:1px solid #eee;'>
  <tr style='background:#111827;color:white;'>
    <th align='left' style='padding:8px;'>Valuer</th><th align='left' style='padding:8px;'>Sector</th>
    <th align='right' style='padding:8px;'>Properties</th><th align='right' style='padding:8px;'>Yes</th>
    <th align='right' style='padding:8px;'>No</th><th align='right' style='padding:8px;'>Pending</th><th align='left' style='padding:8px;'>Status</th>
  </tr>{lines}
</table>
{Button(link, "Open Send Notices")}";

        var subject = $"[VeriApp] Wednesday check - {pendingProps:N0} pending - {b.BatchName}";
        var text = $"Wednesday verification check - {b.BatchName}\nDeadline: {VerificationDeadline.Describe(deadline)}\n" +
                   $"Progress: {done} of {totalProps} verified ({pct}%)\nStill pending: {pendingProps}\n" +
                   string.Join("\n", progress.Where(x => x.PendingProperties > 0).Select(x => $" - {(x.Username.Length == 0 ? "No valuer" : x.ValuerName)}: {x.PendingProperties} pending")) +
                   $"\n\nSend Notices: {link}\n";

        return await SendAsync(b, EmailKind.DataTeamReminder, to, cc, subject, Layout(headline, body), text,
            $"{b.BatchName}_data_team_check_{dayKey}", ct);
    }

    private async Task<bool> SendAsync(
        Batch b, EmailKind kind, List<string> to, List<string> cc,
        string subject, string html, string text, string emlName, CancellationToken ct)
    {
        var extract = await _db.ExtractFiles.AsNoTracking().FirstOrDefaultAsync(x => x.BatchId == b.Id, ct);
        var baseDir = extract is not null
            ? Path.GetDirectoryName(extract.SavedPath) ?? AppContext.BaseDirectory
            : AppContext.BaseDirectory;
        var emlPath = Path.Combine(baseDir, "Reminders", emlName + ".eml");

        EmailSendResult r;
        try
        {
            r = await _email.SendAndArchiveAsync(
                new EmailRequest { To = to, Cc = cc, Subject = subject, BodyHtml = html, BodyText = text }, emlPath, ct);
        }
        catch (Exception ex)
        {
            r = new EmailSendResult { Sent = false, Error = ex.Message, ArchivePath = emlPath };
        }

        _db.EmailArchives.Add(new EmailArchive
        {
            BatchId = b.Id,
            Kind = kind,
            ToAddress = string.Join("; ", to) + (cc.Count > 0 ? "; cc:" + string.Join("; ", cc) : ""),
            FromAddress = "",
            Subject = subject.Length > 255 ? subject[..255] : subject,
            EmlPath = r.ArchivePath ?? emlPath,
            SentAtUtc = DateTime.UtcNow,
            ErrorMessage = r.Sent ? null : r.Error,
            CreatedBy = "reminder-job",
            CreatedAt = DateTime.UtcNow
        });
        await _db.SaveChangesAsync(ct);

        if (!r.Sent) _logger.LogWarning("Reminder email not sent ({Subject}): {Error}", subject, r.Error);
        return r.Sent;
    }

    // ── html helpers ──────────────────────────────────────────────────
    private static string H(string? v) => WebUtility.HtmlEncode(v ?? "");
    private static string Safe(string v) => string.Concat(v.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_'));

    private static string Row(string label, string value, bool highlight = false) => $@"
<tr>
  <td style='padding:8px;border-bottom:1px solid #eee;font-weight:700;width:210px;'>{H(label)}</td>
  <td style='padding:8px;border-bottom:1px solid #eee;{(highlight ? "background:#fff7d6;font-weight:700;" : "")}'>{H(value)}</td>
</tr>";

    private static string Button(string url, string label) => $@"
<div style='text-align:center;margin:28px 0;'>
  <a href='{H(url)}' style='display:inline-block;background:#e6b000;color:#111;text-decoration:none;padding:13px 28px;border-radius:8px;font-weight:800;'>{H(label)}</a>
</div>";

    private static string Layout(string heading, string body) => $@"
<html>
<body style='margin:0;padding:0;background:#f4f4f4;font-family:Segoe UI,Arial,sans-serif;'>
  <table width='100%' cellpadding='0' cellspacing='0' style='background:#f4f4f4;'><tr><td align='center' style='padding:28px 14px;'>
    <table width='720' cellpadding='0' cellspacing='0' style='background:#fff;border-radius:10px;overflow:hidden;border:1px solid #ddd;'>
      <tr><td style='background:#e6b000;padding:18px 24px;'><strong style='font-size:16px;color:#111;'>Valuer Verification System</strong></td></tr>
      <tr><td style='padding:26px 24px;'>
        <h2 style='margin:0 0 12px;color:#111;'>{H(heading)}</h2>
        {body}
        <p style='font-size:12px;color:#777;border-top:1px solid #eee;padding-top:14px;'>Automated reminder from VeriApp.</p>
      </td></tr>
    </table>
  </td></tr></table>
</body>
</html>";
}
