namespace Valuer_Verification_System.Infrastructure.Configuration
{
    /// <summary>appsettings section "Reminders".</summary>
    public sealed class ReminderSettings
    {
        public const string SectionName = "Reminders";

        public bool Enabled { get; set; } = true;

        /// <summary>Weekday the automatic reminder runs. Default Wednesday.</summary>
        public DayOfWeek Day { get; set; } = DayOfWeek.Wednesday;

        /// <summary>South African time, "HH:mm". The job runs once that day, any time after this.</summary>
        public string RunAfter { get; set; } = "08:00";

        /// <summary>Data Team recipients of the Wednesday check. Empty = Email:ProjectManagerEmail (cc Email:NoticeQaManagerEmail).</summary>
        public List<string> DataTeamEmails { get; set; } = new();
    }
}
