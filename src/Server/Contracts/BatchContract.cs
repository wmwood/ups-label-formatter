using System.Text.Json.Serialization;

namespace Server.Contracts;

public static class BatchContract
{
    public const string Route = "/api/batches";
    public const string FileField = "files";
    public const string AccessHeader = "X-Batch-Access";
    public const int MaxFiles = 20;
    public const long MaxFileBytes = 20 * 1024 * 1024;
    public const long MaxTotalFileBytes = 100 * 1024 * 1024;
    public const int MaxPages = 50;
    public static readonly TimeSpan ResultLifetime = TimeSpan.FromMinutes(30);
}

[JsonConverter(typeof(JsonStringEnumConverter<BatchState>))]
public enum BatchState
{
    Queued,
    Running,
    Completed,
    Partial,
    Failed
}

public sealed record BatchReference(string BatchId, string AccessToken);
public sealed record Diagnostic(string Code, string Message);

public sealed record BatchSnapshot(
    string BatchId,
    BatchState State,
    IReadOnlyList<FileOutcome> Files,
    IReadOnlyList<LabelResult> Labels,
    bool ArchiveAvailable,
    Diagnostic? Diagnostic = null);

public sealed record FileOutcome(
    int FileNumber,
    BatchState State,
    int PagesProcessed,
    IReadOnlyList<PageOutcome> Pages,
    Diagnostic? Diagnostic = null);

public sealed record PageOutcome(
    int PageNumber,
    IReadOnlyList<Diagnostic> Diagnostics);

public sealed record LabelResult(
    string LabelId,
    int FileNumber,
    int PageNumber,
    int LabelNumber,
    string FileName,
    bool LowResolution);
