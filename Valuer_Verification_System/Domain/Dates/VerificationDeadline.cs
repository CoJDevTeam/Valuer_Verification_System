using System.Globalization;

namespace Valuer_Verification_System.Domain.Dates
{
    /// <summary>
    /// The weekly verification deadline.
    /// The extract goes to the valuers on Monday, the Data Team checks on Wednesday and the notices go out on Friday,
    /// so valuers must finish by END OF BUSINESS on the WEDNESDAY of the notice-send week.
    /// </summary>
    public static class VerificationDeadline
    {
        public static readonly TimeOnly EndOfBusiness = new(17, 0);

        /// <summary>Wednesday of the week (Monday-Sunday) that contains the notice send date.</summary>
        public static DateOnly ForNoticeSendDate(DateOnly noticeSendDate)
        {
            var mondayBased = ((int)noticeSendDate.DayOfWeek + 6) % 7;   // Mon=0 ... Sun=6
            return noticeSendDate.AddDays(2 - mondayBased);
        }

        /// <summary>e.g. "Wednesday, 9 December 2026 at 17:00"</summary>
        public static string Describe(DateOnly deadline)
            => $"{deadline.ToString("dddd, d MMMM yyyy", CultureInfo.InvariantCulture)} at {EndOfBusiness.ToString("HH:mm", CultureInfo.InvariantCulture)}";

        /// <summary>e.g. "Wed 9 Dec"</summary>
        public static string Short(DateOnly deadline)
            => deadline.ToString("ddd d MMM", CultureInfo.InvariantCulture);
    }
}
