using Colorfly.Agent.Core.Runs;
using Colorfly.Agent.Core.Runs.Events;
using Colorfly.Agent.Core.Tools;

namespace Colorfly.Agent.Core.Exports;

/// <summary>The bytes of files (BR-EXP-E09-42). A reference is a relative path that starts with the id of the tenant.</summary>
public interface IFileStore
{
    /// <summary>Writes a file that nobody sees before it is complete.</summary>
    /// <param name="reference">Where it belongs.</param>
    /// <param name="write">Writes the content.</param>
    /// <param name="ct">Cancels the call; nothing is left then.</param>
    /// <exception cref="FileTooLargeException">It is larger than <c>Files:MaxBytes</c>.</exception>
    Task<StoredBytes> PutAsync(string reference, Func<Stream, CancellationToken, Task> write, CancellationToken ct);

    /// <summary>Null when the file is gone.</summary>
    Stream? Open(string reference);

    /// <summary>Does nothing when there is no such file.</summary>
    void Delete(string reference);

    /// <summary>True when there is room for another file (BR-EXP-E09-46).</summary>
    bool HasRoom();

    /// <summary>Removes what a crash has left behind half written.</summary>
    /// <returns>Number of files.</returns>
    int DeleteLeftovers(DateTimeOffset before);
}

/// <param name="Size">In bytes.</param>
/// <param name="Sha256">Hash of the content.</param>
public sealed record StoredBytes(long Size, byte[] Sha256);

public sealed class FileTooLargeException() : Exception("The file is larger than Files:MaxBytes.");

/// <summary>Files of a user for download.</summary>
public interface IFileDownloads
{
    /// <exception cref="Conversations.NotFoundException">
    /// Unknown, expired, deleted or of somebody else. Nobody can tell which (BR-EXP-E09-31, 45).
    /// </exception>
    Task<FileDownload> OpenAsync(TenantUserContext caller, string fileId, CancellationToken ct);
}

/// <param name="Name">ASCII file name.</param>
/// <param name="Mime">Content type.</param>
/// <param name="Size">In bytes.</param>
/// <param name="RunId">The run that made it.</param>
/// <param name="Content">To be disposed by the caller.</param>
public sealed record FileDownload(string Name, string Mime, long Size, string RunId, Stream Content);

/// <summary>Makes a file from a stored result (FR-EXP-006).</summary>
public interface IExportService
{
    /// <param name="toolCall">The run and the language.</param>
    /// <param name="resultHandle">A result of the same user.</param>
    /// <param name="format">Format of the file.</param>
    /// <param name="includeChart">For docx and pdf: the chart of the answer as a picture, when there is one.</param>
    /// <param name="ct">Cancels the call; the file is then marked as failed.</param>
    /// <exception cref="ExportException">There is no file.</exception>
    Task<ExportedFile> CreateAsync(ToolCall toolCall, string resultHandle, FileFormat format, bool includeChart, CancellationToken ct) =>
        CreateAsync(toolCall, resultHandle, format, includeChart, forceMaskPii: false, ct);

    /// <summary>The same, with the personal data masked whatever the role may see when <paramref name="forceMaskPii"/> is true.</summary>
    /// <param name="toolCall">The run and the language.</param>
    /// <param name="resultHandle">A result of the same user.</param>
    /// <param name="format">Format of the file.</param>
    /// <param name="includeChart">For docx and pdf: the chart of the answer as a picture, when there is one.</param>
    /// <param name="forceMaskPii">For a file sent by WhatsApp while the tenant has not opted in (E10 DR-0131, <c>forceMaskPii</c>).</param>
    /// <param name="ct">Cancels the call; the file is then marked as failed.</param>
    /// <exception cref="ExportException">There is no file.</exception>
    Task<ExportedFile> CreateAsync(ToolCall toolCall, string resultHandle, FileFormat format, bool includeChart, bool forceMaskPii, CancellationToken ct);

    /// <summary>
    /// For <c>create_export</c>: a file of up to <c>Exports:InlineMaxRows</c> rows is made at once, a larger one by the
    /// background job <c>RenderExport</c> (FR-EXP-007, UC-EXP-02), which re-reads the rows on the row scope of the user at
    /// the time it runs (BR-EXP-E09-48).
    /// </summary>
    /// <param name="toolCall">The run and the language.</param>
    /// <param name="resultHandle">A result of the same user.</param>
    /// <param name="format">Format of the file.</param>
    /// <param name="includeChart">For docx and pdf.</param>
    /// <param name="ct">Cancels the call; a job that is queued already goes on.</param>
    /// <exception cref="ExportException">There is no file.</exception>
    async Task<ExportStart> StartAsync(ToolCall toolCall, string resultHandle, FileFormat format, bool includeChart, CancellationToken ct) =>
        new(await CreateAsync(toolCall, resultHandle, format, includeChart, ct));

    /// <summary>The first rows of a stored result for the body of an email (E10 BR-DLV-E10-43), or null without any.</summary>
    /// <param name="toolCall">The run and the language.</param>
    /// <param name="resultHandle">A result of the same user.</param>
    /// <param name="maxRows">Rows at most.</param>
    /// <param name="maxColumns">Columns at most.</param>
    /// <param name="ct">Cancels the call.</param>
    Task<ReportPreview?> PreviewAsync(ToolCall toolCall, string resultHandle, int maxRows, int maxColumns, CancellationToken ct) =>
        Task.FromResult<ReportPreview?>(null);
}

/// <summary>A file made, or one whose job is queued.</summary>
/// <param name="File">For a queued one: id, name, format and end; no size, and rows only when they are known.</param>
public sealed record ExportStart(ExportedFile File)
{
    /// <summary>True when a background job makes it.</summary>
    public bool Pending { get; init; }

    /// <summary>For a queued file: "Preparing a large file", and whether it waits behind others.</summary>
    public NoticePart? Notice { get; init; }
}

/// <summary>The run that queued background files waits for them before it ends (UC-EXP-02 step 5).</summary>
public interface IPendingExports
{
    /// <summary>
    /// Waits at most <c>Exports:InlineWaitSeconds</c> and at most <paramref name="longest"/>. A file the run gets here is
    /// not also put into the thread. When the wait ends without it, or <paramref name="ct"/> is cancelled because the client
    /// has gone, the job goes on and puts the file into the thread when it is done [DR-0125].
    /// </summary>
    /// <param name="run">The run that queued them.</param>
    /// <param name="files">The queued files, as <see cref="ExportStart.File"/> gave them.</param>
    /// <param name="longest">What the run has left.</param>
    /// <param name="ct">The run.</param>
    Task<IReadOnlyList<PendingOutcome>> WaitAsync(RunContext run, IReadOnlyList<ExportedFile> files, TimeSpan longest, CancellationToken ct);

    /// <summary>The run ends without waiting for these files: the jobs put them into the thread. Never throws.</summary>
    Task ReleaseAsync(RunContext run, IReadOnlyList<ExportedFile> files);
}

/// <param name="FileId">The file.</param>
/// <param name="Ready">The file when it is ready; null otherwise.</param>
/// <param name="Failed">True when the job has given up; the run tells the user.</param>
public sealed record PendingOutcome(string FileId, ExportedFile? Ready, bool Failed);

/// <summary>An explicit cancel of a run stops its background exports as well (UC-EXP-02 5b); a lost connection does not.</summary>
public interface IExportCancels
{
    /// <summary>Notes the cancel for every queued or running export of the run; the jobs stop within a second or so.</summary>
    Task CancelRunAsync(TenantUserContext caller, RunId runId, CancellationToken ct);
}

/// <summary>Draws a chart of an answer as a PNG picture (UC-EXP-06), offline. Fails within its own time limit.</summary>
public interface IChartRenderer
{
    /// <param name="chart">A chart as the composer built it from stored rows.</param>
    /// <param name="scale">1 for the chat and email, 2 for docx and pdf.</param>
    /// <param name="language">For the words of units.</param>
    /// <param name="ct">Cancels the drawing.</param>
    /// <returns>A picture of 1200 × 675 CSS pixels times <paramref name="scale"/>.</returns>
    Task<byte[]> RenderPngAsync(ChartPart chart, int scale, Language.ReplyLanguage language, CancellationToken ct);
}

/// <param name="Part">What the user gets.</param>
/// <param name="Title">Title of the report.</param>
/// <param name="Tier">1, 2 or 3.</param>
/// <param name="RetentionDays">How long it can be downloaded.</param>
public sealed record ExportedFile(FilePart Part, string Title, int Tier, int RetentionDays);

/// <param name="code">One of <see cref="ExportErrors"/>.</param>
/// <param name="message">Plain English for the model.</param>
public sealed class ExportException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;

    /// <summary>For <see cref="ExportErrors.Unavailable"/>: the formats there are.</summary>
    public IReadOnlyList<string> Formats { get; init; } = [];

    /// <summary>Whether another call in the same run makes sense.</summary>
    public bool Retryable { get; init; }
}

/// <summary>Tool errors of an export (E09 §5).</summary>
public static class ExportErrors
{
    public const string ResultNotFound = "RESULT_NOT_FOUND";
    public const string Unavailable = "EXPORT_FORMAT_UNAVAILABLE";
    public const string NoData = "EXPORT_NO_DATA";
    public const string SourceFailed = "EXPORT_SOURCE_FAILED";
    public const string TooLarge = "EXPORT_TOO_LARGE";
    public const string Failed = "EXPORT_FAILED";
    public const string StorageFull = "EXPORT_STORAGE_FULL";
    public const string RateLimited = "EXPORT_RATE_LIMITED";
}
