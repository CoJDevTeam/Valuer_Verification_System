using System.Text;

namespace Valuer_Verification_System.Services.Notice
{
    /// <summary>
    /// One place that decides where the Section 78 notice files live and what they are called.
    ///
    ///   {Root}\Section 78 Notice\{MMMM yyyy}\{Batch}\PDF\    {Property Desc}_{week}_{timestamp}.pdf
    ///   {Root}\Section 78 Notice\{MMMM yyyy}\{Batch}\Email\  email_{Property Desc}_{week}_{timestamp}.eml
    ///   {Root}\Section 78 Notice\{MMMM yyyy}\{Batch}\QA\     QA approval email copy
    ///
    /// The PDF folder also holds _index.csv (RowId, ValuationKey, file name) so the send step
    /// always finds the right PDF for a row, even though the file name has no id in it.
    /// </summary>
    public static class NoticeFiles
    {
        private const int MaxDescLength = 80;          // keeps the full path under the Windows limit
        private const string IndexName = "_index.csv";
        private static readonly object IndexLock = new();

        public const string PdfFolderName = "PDF";
        public const string EmailFolderName = "Email";
        public const string QaFolderName = "QA";

        /// <summary>The "week" part of the file name, e.g. 20261130_To_20261206.</summary>
        public static string Week(DateOnly weekStart, DateOnly weekEnd)
            => $"{weekStart:yyyyMMdd}_To_{weekEnd:yyyyMMdd}";

        public static string Stamp(DateTime? at = null) => (at ?? DateTime.Now).ToString("yyyyMMdd_HHmmss");

        public static string PdfName(string? propertyDesc, string week, string stamp)
            => $"{Clean(propertyDesc)}_{week}_{stamp}.pdf";

        public static string EmlName(string? propertyDesc, string week, string stamp)
            => $"email_{Clean(propertyDesc)}_{week}_{stamp}.eml";

        /// <summary>Never overwrite: if the name is taken (same property, same second), add the row id.</summary>
        public static string Unique(string folder, string fileName, int rowId)
        {
            var path = Path.Combine(folder, fileName);
            if (!File.Exists(path)) return path;
            var ext = Path.GetExtension(fileName);
            return Path.Combine(folder, $"{Path.GetFileNameWithoutExtension(fileName)}_{rowId}{ext}");
        }

        // ── index of printed PDFs ─────────────────────────────────────────
        public static void RecordPdf(string pdfFolder, int rowId, string? valuationKey, string fileName)
        {
            lock (IndexLock)
                File.AppendAllText(Path.Combine(pdfFolder, IndexName),
                    $"{rowId},{(valuationKey ?? "").Replace(",", " ")},{fileName}{Environment.NewLine}", Encoding.UTF8);
        }

        /// <summary>The newest printed PDF of a row, or null if it was never printed.</summary>
        public static string? FindPdf(string pdfFolder, int rowId, string? valuationKey)
        {
            if (!Directory.Exists(pdfFolder)) return null;

            var index = Path.Combine(pdfFolder, IndexName);
            if (File.Exists(index))
            {
                string[] lines;
                lock (IndexLock) lines = File.ReadAllLines(index, Encoding.UTF8);
                for (var i = lines.Length - 1; i >= 0; i--)
                {
                    var p = lines[i].Split(',', 3);
                    if (p.Length == 3 && p[0] == rowId.ToString())
                    {
                        var path = Path.Combine(pdfFolder, p[2].Trim());
                        if (File.Exists(path)) return path;
                    }
                }
            }
            return null;
        }

        private static string Clean(string? s)
        {
            if (string.IsNullOrWhiteSpace(s)) return "UNKNOWN";
            var bad = Path.GetInvalidFileNameChars().Concat(new[] { ':', '/', '\\' }).Distinct().ToArray();
            var t = string.Concat(s.Trim().Select(c => bad.Contains(c) ? '_' : c)).Trim().TrimEnd('.');
            if (t.Length > MaxDescLength) t = t[..MaxDescLength].TrimEnd();
            return t.Length == 0 ? "UNKNOWN" : t;
        }
    }
}
