using System.Diagnostics;
using System.Globalization;
using Colorfly.Agent.Core.AgentLoop;
using Colorfly.Agent.Core.Answers;
using Colorfly.Agent.Core.Audit;
using Colorfly.Agent.Core.Conversations;
using Colorfly.Agent.Core.Exports;
using Colorfly.Agent.Core.Language;
using Colorfly.Agent.Core.Privacy;
using Colorfly.Agent.Core.Results;
using Colorfly.Agent.Core.Runs;
using Colorfly.Agent.Core.Runs.Events;
using Colorfly.Agent.Core.Tools;
using Colorfly.Agent.Infrastructure.Queries;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Colorfly.Agent.Infrastructure.Exports;

/// <summary>
/// Makes files (UC-EXP-01): while the user waits, up to the row cap of exports and within the time limit, and for
/// <c>create_export</c> of more than <c>Exports:InlineMaxRows</c> rows by the background job <c>RenderExport</c>
/// (UC-EXP-02), which <see cref="ExportJob"/> runs.
/// </summary>
internal sealed partial class ExportService(
    IResultStore results,
    IAgentDataSource files,
    ExportQuery query,
    IEnumerable<IFileRenderer> renderers,
    IEnumerable<IChartRenderer> charts,
    AnswerParts answers,
    IFileStore store,
    SqlFileIndex index,
    ExportJobStore jobs,
    ExportBackground background,
    IAuditLog audit,
    IOptions<ExportOptions> exportOptions,
    IOptions<FileOptions> fileOptions,
    IOptions<InterpretationOptions> interpretation,
    IOptions<QueryOptions> queryOptions,
    TimeProvider time,
    ILogger<ExportService> logger) : IExportService
{
    private static readonly TimeSpan CleanupTime = TimeSpan.FromSeconds(5);

    private readonly Dictionary<FileFormat, IFileRenderer> renderers = renderers.ToDictionary(renderer => renderer.Format);

    private readonly IChartRenderer? chart = charts.FirstOrDefault();

    public async Task<ExportedFile> CreateAsync(ToolCall toolCall, string resultHandle, FileFormat format, bool includeChart, bool forceMaskPii, CancellationToken ct)
    {
        var prepared = await PrepareAsync(toolCall, resultHandle, format, forceMaskPii, ct);
        return await RenderInlineAsync(toolCall, prepared, includeChart, ct);
    }

    public async Task<ReportPreview?> PreviewAsync(ToolCall toolCall, string resultHandle, int maxRows, int maxColumns, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(toolCall);
        var caller = toolCall.Run.Caller;
        Core.Answers.DataAnswer? answer;
        try
        {
            answer = await results.GetAnswerAsync(caller, resultHandle, ct);
        }
        catch (NotFoundException)
        {
            return null; // expired since the file was made: the email goes without a table
        }

        if (answer is null || answer.View.RowCount == 0)
        {
            return null;
        }

        var reader = await results.OpenReaderAsync(caller, answer.View.ResultHandle, ct);
        return await ExportDocuments.PreviewAsync(
            toolCall.Run, answer, reader, files.Current.TextsOf(toolCall.Language), toolCall.Language, interpretation.Value.StaleAfterDays, time.GetUtcNow(),
            maxRows, maxColumns, ct);
    }

    public async Task<ExportStart> StartAsync(ToolCall toolCall, string resultHandle, FileFormat format, bool includeChart, CancellationToken ct)
    {
        var prepared = await PrepareAsync(toolCall, resultHandle, format, forceMaskPii: false, ct);
        var view = prepared.Answer.View;

        // A result cut at the chat cap has more rows than it holds: the job reads them all (BR-EXP-E09-15).
        if (background.Queue is not { } queue || (view.RowCount <= exportOptions.Value.InlineMaxRows && !NeedsRerun(view)))
        {
            return new(await RenderInlineAsync(toolCall, prepared, includeChart, ct));
        }

        var file = prepared.File;
        var run = toolCall.Run;
        var options = exportOptions.Value;
        var waitUntil = time.GetUtcNow().AddSeconds(options.InlineWaitSeconds + options.JobTimeoutSeconds); // the run lets go sooner
        if (!await jobs.TryAddAsync(run, file, new(includeChart, MaskPii: false, toolCall.Today, waitUntil), options.MaxPerUserPerHour, ct))
        {
            throw RateLimited();
        }

        // The row is there: the job must be queued even when the client goes now, or the row would wait for ever.
        var queued = await jobs.CountActiveAsync(run.Caller.TenantId, file.Id, time.GetUtcNow().AddSeconds(-options.Queue.StaleSeconds), CancellationToken.None) >= options.Queue.MaxPerTenant;
        var jobId = queue.Enqueue(run.Caller.TenantId, file.Id);
        await jobs.SetJobIdAsync(run.Caller.TenantId, file.Id, jobId, CancellationToken.None);
        LogQueued(file.Id, jobId, view.RowCount, view.Truncated, queued);

        var texts = files.Current.TextsOf(toolCall.Language).Notices;
        var rows = IndianFormatter.Number(view.RowCount);
        var text = texts.Fill(view.Truncated ? "export_large_more" : "export_large", ("rows", rows));
        if (queued)
        {
            text += " " + texts.Get("export_queued"); // E2: the job waits for a place of the tenant
        }

        var part = new FilePart(file.Id, format, file.Name, 0, file.ExpiresAt) { RowCount = view.Truncated ? null : view.RowCount };
        return new(new(part, prepared.Answer.Labels.Title, prepared.Answer.Spec.Tier, fileOptions.Value.ExpiryDays))
        {
            Pending = true,
            Notice = new(NoticeLevel.Info, NoticeCode.ExportQueued, Core.Text.SafeText.Cut(text, 300)),
        };
    }

    /// <summary>
    /// The render of the job <c>RenderExport</c>, on the row of the file: the stored result, read again with the export cap
    /// and the row scope of the user at this time when it was cut (BR-EXP-E09-48). Does not mark the row as failed: the job
    /// decides on a retry.
    /// </summary>
    /// <returns>Null when the row was taken out of use meanwhile (thread deleted, user erased); the bytes are gone then.</returns>
    /// <exception cref="ExportException">There is no file.</exception>
    public async Task<ExportedFile?> RenderForJobAsync(ToolCall toolCall, JobRow row, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(toolCall);
        ArgumentNullException.ThrowIfNull(row);
        var caller = toolCall.Run.Caller;
        var format = ExportFileName.FormatOf(row.Format);
        if (!renderers.TryGetValue(format, out var renderer))
        {
            throw new ExportException(ExportErrors.Unavailable, "This format is not available.");
        }

        var answer = await FindAsync(caller, row.ResultHandle ?? "", ct);
        var unmasked = !row.MaskPii && PiiMasker.SeesPii(caller); // the role policy of now (E15 FR-SEC-005)
        var file = new NewFile(row.Id, row.ResultHandle ?? "", row.Format, row.Name, row.Mime, row.Reference, row.Tier, row.Language, row.CreatedAt, row.ExpiresAt)
        {
            ContainsPii = unmasked && answer.View.Columns.Any(column => column.Pii),
        };
        return await RenderAsync(toolCall, new(renderer, answer, file, unmasked), row.IncludeChart, ct);
    }

    private async Task<Prepared> PrepareAsync(ToolCall toolCall, string resultHandle, FileFormat format, bool forceMaskPii, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(toolCall);
        var caller = toolCall.Run.Caller;
        // The formats of the phase, less those the tenant has turned off (E09 §4.1 step 3).
        var allowed = caller.Tenant.Settings.ExportFormats;
        var offered = renderers.Keys
            .Where(exportOptions.Value.IsEnabled)
            .Where(known => allowed is null || allowed.Contains(ExportFileName.ExtensionOf(known), StringComparer.OrdinalIgnoreCase))
            .ToList();
        if (!offered.Contains(format) || !renderers.TryGetValue(format, out var renderer))
        {
            throw new ExportException(
                ExportErrors.Unavailable,
                offered.Count == 0
                    ? "Files are turned off for this company. Say so."
                    : $"This format is not available. Offer {string.Join(" or ", offered.Select(NameOf))}.")
            {
                Formats = [.. offered.Select(ExportFileName.ExtensionOf)],
                Retryable = offered.Count > 0,
            };
        }

        var answer = await FindAsync(caller, resultHandle, ct);
        if (answer.IsEmpty)
        {
            throw new ExportException(ExportErrors.NoData, "The result has no figures, so there is nothing to put into a file. Say so.");
        }

        if (!store.HasRoom())
        {
            LogStorageFull(fileOptions.Value.MinFreeBytes);
            throw new ExportException(ExportErrors.StorageFull, "There is no room for new files at the moment. The user can try again later.");
        }

        var now = time.GetUtcNow();
        var id = FileIds.New();
        var name = ExportFileName.Of(answer.Spec, format, now);
        var reference = string.Create(
            CultureInfo.InvariantCulture, $"{caller.TenantId:D}/{now.UtcDateTime:yyyy}/{now.UtcDateTime:MM}/{now.UtcDateTime:dd}/{id}.{ExportFileName.ExtensionOf(format)}");
        var expires = now.AddDays(fileOptions.Value.ExpiryDays);

        // The role policy of now decides, as in the chat (E15 FR-SEC-005); WhatsApp can ask for masks anyway (DR-0131).
        var unmasked = !forceMaskPii && PiiMasker.SeesPii(caller);
        var file = new NewFile(
            id, resultHandle, ExportFileName.ExtensionOf(format), name, ExportFileName.MimeOf(format), reference, answer.Spec.Tier,
            ReplyLanguages.TagOf(toolCall.Language), now, expires)
        {
            ContainsPii = unmasked && answer.View.Columns.Any(column => column.Pii),
        };
        return new(renderer, answer, file, unmasked);
    }

    private ExportException RateLimited() => new(
        ExportErrors.RateLimited, $"The user has reached the limit of {exportOptions.Value.MaxPerUserPerHour} files per hour. Say so.");

    /// <summary>A result cut below the export cap: the file reads the rows again with that cap (UC-EXP-01 step 4).</summary>
    private bool NeedsRerun(Core.Results.ModelResultView view) => view.Truncated && view.RowCount < queryOptions.Value.CapOf(Core.Queries.QueryPurpose.Export);

    private async Task<ExportedFile> RenderInlineAsync(ToolCall toolCall, Prepared prepared, bool includeChart, CancellationToken ct)
    {
        var caller = toolCall.Run.Caller;
        var file = prepared.File;
        if (!await index.TryAddAsync(toolCall.Run, file, exportOptions.Value.MaxPerUserPerHour, ct))
        {
            throw RateLimited();
        }

        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(exportOptions.Value.InlineRenderTimeoutSeconds), time);
        using var both = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token);
        try
        {
            return await RenderAsync(toolCall, prepared, includeChart, both.Token)
                ?? throw new ExportException(ExportErrors.Failed, "The file could not be made. The user can try again.");
        }
        catch (Exception ex)
        {
            var failure = FailureOf(ex, ct);
            LogFailed(file.Id, failure.Code, ex.GetType().Name);
            await CleanUpAsync(caller.TenantId, file.Id, failure.Code);
            ct.ThrowIfCancellationRequested();
            throw failure;
        }
    }

    /// <summary>What the model is told about a render that failed.</summary>
    internal static ExportException FailureOf(Exception ex, CancellationToken ct) => ex switch
    {
        ExportException known => known,
        FileTooLargeException => new(ExportErrors.TooLarge, "The file would be too large. Suggest a filter or a shorter period."),
        OperationCanceledException when ct.IsCancellationRequested => new("CANCELLED", "cancelled"),
        OperationCanceledException => new(ExportErrors.Failed, "It took too long to make the file. Suggest a filter or a shorter period."),
        _ => new ExportException(ExportErrors.Failed, "The file could not be made. The user can try again."),
    };

    /// <summary>
    /// Writes the file of a row in status Rendering: the rows again when the result was cut, then the bytes (atomically,
    /// BR-EXP-E09-43), then Ready. A failure leaves no bytes; the row is the caller's.
    /// </summary>
    /// <returns>Null when the row was no longer Rendering at the end: its bytes are deleted again.</returns>
    private async Task<ExportedFile?> RenderAsync(ToolCall toolCall, Prepared prepared, bool includeChart, CancellationToken ct)
    {
        var caller = toolCall.Run.Caller;
        var (renderer, answer, file, unmasked) = prepared;
        var format = ExportFileName.FormatOf(file.Format);
        using var span = AgentTelemetry.Source.StartActivity("exp.render");
        span?.SetTag("colorfly.export.format", file.Format);
        var started = time.GetTimestamp();
        try
        {
            if (NeedsRerun(answer.View))
            {
                answer = await query.RunAsync(toolCall, answer, ct);
                await results.SaveAnswerAsync(caller, answer, ct);
            }

            var extras = format is FileFormat.Docx or FileFormat.Pdf ? await ExtrasAsync(toolCall, file.ResultHandle, includeChart, ct) : null;
            var rows = 0;
            var reader = await results.OpenReaderAsync(caller, answer.View.ResultHandle, ct);
            var words = files.Current.TextsOf(toolCall.Language);
            var document = ExportDocuments.Build(
                toolCall.Run, answer, reader, words, toolCall.Language, interpretation.Value.StaleAfterDays, file.CreatedAt, extras, unmasked);
            var bytes = await store.PutAsync(file.Reference, async (stream, token) => rows = await renderer.RenderAsync(document, stream, token), ct);
            if (!await index.SetReadyAsync(caller.TenantId, file.Id, answer.View.ResultHandle, bytes, rows, reader.Truncated, file.ContainsPii, ct))
            {
                store.Delete(file.Reference); // a thread deletion or an erasure has taken the row out of use
                return null;
            }

            var elapsed = time.GetElapsedTime(started);
            span?.SetTag("colorfly.export.rows", rows).SetTag("colorfly.export.bytes", bytes.Size);
            await audit.WriteEventAsync(
                new("file.created", caller.UserId, AuditOutcome.Succeeded)
                {
                    TenantId = caller.TenantId,
                    RunId = toolCall.Run.RunId.Value,
                    Payload = new Dictionary<string, object?>
                    {
                        ["fileId"] = file.Id,
                        ["format"] = file.Format,
                        ["rows"] = rows,
                        ["truncated"] = reader.Truncated,
                        ["sizeBytes"] = bytes.Size,
                        ["containsPii"] = file.ContainsPii,
                        ["tier"] = answer.Spec.Tier,
                        ["durationMs"] = (int)elapsed.TotalMilliseconds,
                    },
                },
                ct);
            LogCreated(file.Id, file.Format, rows, bytes.Size, (int)elapsed.TotalMilliseconds);
            return new(
                new(file.Id, format, file.Name, bytes.Size, file.ExpiresAt) { RowCount = rows, Truncated = reader.Truncated },
                answer.Labels.Title, answer.Spec.Tier, fileOptions.Value.ExpiryDays);
        }
        catch
        {
            span?.SetStatus(ActivityStatusCode.Error);
            throw;
        }
    }

    private static string NameOf(FileFormat format) => format switch
    {
        FileFormat.Xlsx => "Excel (xlsx)",
        FileFormat.Csv => "CSV (csv)",
        FileFormat.Docx => "Word (docx)",
        FileFormat.Pdf => "PDF (pdf)",
        _ => ExportFileName.ExtensionOf(format),
    };

    /// <summary>
    /// The narrative and the chart of the answer that showed the result, and the limits of a document. A chart that cannot be
    /// drawn leaves the words "Chart unavailable" (E09 §3.6 E1); the file is made all the same.
    /// </summary>
    private async Task<DocumentExtras> ExtrasAsync(ToolCall toolCall, string resultHandle, bool includeChart, CancellationToken ct)
    {
        var (narrative, shown) = await answers.FindAsync(toolCall.Run.Caller, toolCall.Run.ThreadId, resultHandle, ct);
        ChartImage? image = null;
        var failed = false;
        if (includeChart && shown is not null)
        {
            try
            {
                image = chart is null ? null : new(await chart.RenderPngAsync(shown, scale: 2, toolCall.Language, ct), shown.AltText);
                failed = image is null;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                LogChartFailed(ex.GetType().Name);
                failed = true;
            }
        }

        return new()
        {
            Narrative = narrative,
            Chart = image,
            ChartFailed = failed,
            MaxRows = exportOptions.Value.DocMaxRows,
            MaxColumns = exportOptions.Value.DocMaxColumns,
        };
    }

    private async Task<Core.Answers.DataAnswer> FindAsync(TenantUserContext caller, string handle, CancellationToken ct)
    {
        try
        {
            return await results.GetAnswerAsync(caller, handle, ct) ?? throw new NotFoundException(RefTypes.Result);
        }
        catch (NotFoundException)
        {
            throw new ExportException(
                ExportErrors.ResultNotFound, "There is no such result, or it has expired. Query the data again, then export the new result.") { Retryable = true };
        }
    }

    /// <summary>Also after a cancel, so that no row stays "Rendering". What is missed here, the purge finds.</summary>
    private async Task CleanUpAsync(Guid tenantId, string id, string code)
    {
        using var limit = new CancellationTokenSource(CleanupTime);
        try
        {
            await index.SetFailedAsync(tenantId, id, code, limit.Token);
        }
        catch (Exception ex) when (ex is RunStoreException or OperationCanceledException or IOException or UnauthorizedAccessException)
        {
            LogNotCleaned(id, ex.GetType().Name);
        }
    }

    private sealed record Prepared(IFileRenderer Renderer, Core.Answers.DataAnswer Answer, NewFile File, bool Unmasked);

    [LoggerMessage(EventId = 9001, EventName = "export.created", Level = LogLevel.Information, Message = "File {fileId}: {format}, {rows} rows, {bytes} bytes in {milliseconds} ms")]
    private partial void LogCreated(string fileId, string format, int rows, long bytes, int milliseconds);

    [LoggerMessage(EventId = 9002, EventName = "export.failed", Level = LogLevel.Warning, Message = "File {fileId} was not made: {code}, {error}")]
    private partial void LogFailed(string fileId, string code, string error);

    [LoggerMessage(EventId = 9003, EventName = "export.not_cleaned", Level = LogLevel.Warning, Message = "File {fileId} could not be marked as failed: {error}")]
    private partial void LogNotCleaned(string fileId, string error);

    [LoggerMessage(EventId = 9005, EventName = "export.chart_failed", Level = LogLevel.Warning, Message = "The chart of a document could not be drawn: {error}")]
    private partial void LogChartFailed(string error);

    [LoggerMessage(EventId = 9006, EventName = "export.queued", Level = LogLevel.Information,
        Message = "File {fileId} goes to job {jobId}: {rows} rows (cut: {cut}), waits behind others: {queued}")]
    private partial void LogQueued(string fileId, string jobId, int rows, bool cut, bool queued);

    [LoggerMessage(EventId = 9004, EventName = "export.storage_full", Level = LogLevel.Error, Message = "No new files: the files volume has less than {minimum} bytes left")]
    private partial void LogStorageFull(long minimum);
}
