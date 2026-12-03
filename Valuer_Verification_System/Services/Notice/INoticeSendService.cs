using Valuer_Verification_System.Models.Notice;

namespace Valuer_Verification_System.Services.Notice
{
    public interface INoticeSendService
    {
        /// <summary>
        /// Email copy folder: {RootPath}\Section 78 Notice\{MMMM yyyy}\{batchName}\Email
        /// </summary>
        string BuildEmailFolder(DateOnly extractionDate, string batchName, string weekTableName);

        Task<SendChunkResult> SendChunkAsync(
            int batchId,
            string weekTableName,
            int offset,
            int chunkSize,
            CancellationToken ct);
    }

    public sealed class SendChunkResult
    {
        public bool Success { get; set; }
        public int Sent { get; set; }
        public int Total { get; set; }
        public bool Done { get; set; }
        public string? CurrentProperty { get; set; }
        public List<string> Errors { get; set; } = new();
    }
}