using Microsoft.Extensions.Options;
using Valuer_Verification_System.Infrastructure.Configuration;

namespace Valuer_Verification_System.Services.Notifications;

/// <summary>
/// Checks every minute. On the reminder day (default Wednesday, Reminders:Day), once, any time after
/// Reminders:RunAfter (default 08:00 South African time), it runs the weekly reminder job.
/// "Any time after" means an app start at 09:30 still sends it; the job's dedup keys stop a second send.
/// </summary>
public sealed class NotificationHostedService : BackgroundService
{
    private readonly IServiceProvider _sp;
    private readonly ReminderSettings _cfg;
    private readonly ILogger<NotificationHostedService> _logger;

    public NotificationHostedService(
        IServiceProvider sp,
        IOptions<ReminderSettings> cfg,
        ILogger<NotificationHostedService> logger)
    {
        _sp = sp;
        _cfg = cfg.Value;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("Reminder background service started (day {Day}, after {After}, enabled {On}).",
            _cfg.Day, _cfg.RunAfter, _cfg.Enabled);

        if (!TimeOnly.TryParse(_cfg.RunAfter, out var runAfter)) runAfter = new TimeOnly(8, 0);

        DateOnly lastAttemptedRun = default;
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));

        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                var nowZa = GetNowZa();
                var today = DateOnly.FromDateTime(nowZa);

                if (!_cfg.Enabled || today.DayOfWeek != _cfg.Day) continue;
                if (TimeOnly.FromDateTime(nowZa) < runAfter || lastAttemptedRun == today) continue;

                lastAttemptedRun = today;

                try
                {
                    using var scope = _sp.CreateScope();
                    var job = scope.ServiceProvider.GetRequiredService<INotificationReminderJob>();

                    _logger.LogInformation("Running the weekly verification reminder for {Date}.", today);
                    var r = await job.RunAsync(manual: false, stoppingToken);
                    _logger.LogInformation("Weekly verification reminder finished: {Message}", r.Message);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Weekly verification reminder failed for {Date}.", today);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // normal shutdown
        }

        _logger.LogInformation("Reminder background service stopped.");
    }

    private static DateTime GetNowZa()
    {
        TimeZoneInfo tz;
        try { tz = TimeZoneInfo.FindSystemTimeZoneById("South Africa Standard Time"); }
        catch (TimeZoneNotFoundException) { tz = TimeZoneInfo.FindSystemTimeZoneById("Africa/Johannesburg"); }
        return TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, tz);
    }
}
