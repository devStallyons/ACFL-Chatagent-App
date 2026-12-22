using System.Collections.Concurrent;
using System.Text.Encodings.Web;
using System.Text.Json;
using Colorfly.Agent.Core.Answers;
using Colorfly.Agent.Core.Audit;
using Colorfly.Agent.Core.Exports;
using Colorfly.Agent.Core.Language;
using Colorfly.Agent.Core.Runs;
using Colorfly.Agent.Core.Runs.Events;
using Colorfly.Agent.Core.Tenancy;
using Colorfly.Agent.Core.Tools;
using Hangfire;
using Hangfire.Common;
using Hangfire.States;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Colorfly.Agent.Infrastructure.Exports;

/// <summary>Where the job <c>RenderExport(fileId)</c> goes: the Hangfire queue <c>exports</c>, or a test.</summary>
internal interface IExportQueue
{
    /// <returns>The id of the job.</returns>
    string Enqueue(Guid tenantId, string fileId);

    /// <returns>The id of the job.</returns>
    string Schedule(Guid tenantId, string fileId, TimeSpan delay);
}

/// <summary>Hangfire on the agent database, schema <c>hangfire</c>. Automatic retries are off: the job retries itself (UC-EXP-02 E1).</summary>
internal sealed class HangfireExportQueue(Lazy<JobStorage> storage, IOptions<ExportOptions> options) : IExportQueue
{
    private readonly Lazy<BackgroundJobClient> client = new(() => new(storage.Value));

    public string Enqueue(Guid tenantId, string fileId) =>
        client.Value.Create(JobOf(tenantId, fileId), new EnqueuedState(options.Value.Queue.Name));

    public string Schedule(Guid tenantId, string fileId, TimeSpan delay) =>
        client.Value.Create(JobOf(tenantId, fileId), new ScheduledState(delay));

    private Job JobOf(Guid tenantId, string fileId) =>
        Job.FromExpression<ExportJob>(job => job.RunAsync(tenantId, fileId, CancellationToken.None), options.Value.Queue.Name);
}

/// <summary>Whether <c>create_export</c> may hand large files to the job: only a host that runs the queue or sends jobs to one.</summary>
/// <param name="Queue">Null: every file is made while the user waits (the admin CLI and the evaluation).</param>
internal sealed record ExportBackground(IExportQueue? Queue);

/// <summary>
/// The job <c>RenderExport(fileId)</c> (UC-EXP-02 steps 4 and 5a, E1, E2, 5b): waits for a place of its tenant, renders on
/// the row scope of the user at this time, retries once, and puts the file, or the notice that there is none, into the
/// thread when no run waits for it any more.
/// </summary>
internal sealed partial class ExportJob(
    ExportJobStore store,
    ExportJobs coordination,
    Lazy<ExportService> exports,
    ITenantRegistry tenants,
    IExportQueue queue,
    IAuditLog audit,
    TimeProvider time,
    IOptions<ExportOptions> options,
    ILogger<ExportJob> logger)
{
    internal const string Cancelled = "CANCELLED";

    /// <summary>How long a finished file waits for the answer of its run in the thread.</summary>
    private static readonly TimeSpan HandOverPatience = TimeSpan.FromMinutes(30);

    private static readonly TimeSpan HandOverRetry = TimeSpan.FromSeconds(3);

    /// <summary>How often a done file looks whether the run that waits for it is still there.</summary>
    private static readonly TimeSpan WaitingRunRecheck = TimeSpan.FromSeconds(15);

    private static readonly JsonElement NoArguments = JsonDocument.Parse("{}").RootElement.Clone();

    [AutomaticRetry(Attempts = 0)]
    public async Task RunAsync(Guid tenantId, string fileId, CancellationToken ct)
    {
        if (await store.GetAsync(tenantId, fileId, ct) is not { } row)
        {
            return;
        }

        if (row.IsFinal)
        {
            await HandOverAsync(row, ct);
            return;
        }

        var settings = options.Value;
        if (row.Status != "Pending"
            && !await store.TryReclaimStaleAsync(tenantId, fileId, time.GetUtcNow().AddSeconds(-settings.Queue.StaleSeconds), ct))
        {
            return; // another worker renders it; Hangfire runs a job again whose server has died
        }

        if (row.CancelRequested)
        {
            await FinishAsync(row, Cancelled, ct);
            return;
        }

        if (!tenants.TryGetById(tenantId, out var entry) || entry.Status != TenantStatus.Enabled)
        {
            await FinishAsync(row, "TENANT_DISABLED", ct);
            return;
        }

        var now = time.GetUtcNow();
        if (!await store.TryStartAsync(tenantId, fileId, settings.Queue.MaxPerTenant, now, now.AddSeconds(-settings.Queue.StaleSeconds), ct))
        {
            // All places of the tenant are taken: the job waits in the queue without holding a worker (BR-EXP-E09-16).
            var next = queue.Schedule(tenantId, fileId, TimeSpan.FromSeconds(settings.Queue.WaitSeconds));
            await store.SetJobIdAsync(tenantId, fileId, next, ct);
            return;
        }

        await RenderAsync(row with { Status = "Rendering", Attempts = row.Attempts + 1 }, entry, ct);
    }

    private async Task RenderAsync(JobRow row, TenantEntry entry, CancellationToken ct)
    {
        var settings = options.Value;
        using var cancel = new CancellationTokenSource();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(settings.JobTimeoutSeconds), time);
        using var work = CancellationTokenSource.CreateLinkedTokenSource(ct, cancel.Token, limit.Token);
        using var registration = coordination.Register(row.Id, cancel);
        using var beating = CancellationTokenSource.CreateLinkedTokenSource(work.Token);
        var beat = BeatAsync(row, cancel, beating.Token);
        try
        {
            var caller = new TenantUserContext(TenantContext.ForBackgroundWork(entry), row.UserId, row.Role, row.Client.Length > 0 ? row.Client : "export-job");
            var run = new RunContext(new RunId(row.RunId), row.ThreadId, caller, row.RunStartedAt);
            var toolCall = new ToolCall(run, NoArguments, "", row.Today, LanguageOf(row.Language), null);
            var file = await exports.Value.RenderForJobAsync(toolCall, row, work.Token);
            await StopAsync(beating, beat);
            if (file is null)
            {
                return; // taken out of use meanwhile
            }

            LogReady(row.Id, row.Attempts);
            coordination.Signal(row.Id);
            if (await store.GetAsync(row.TenantId, row.Id, ct) is { } ready)
            {
                await HandOverAsync(ready, ct);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested || cancel.IsCancellationRequested)
        {
            await StopAsync(beating, beat);
            var failure = ExportService.FailureOf(ex, CancellationToken.None);
            var code = cancel.IsCancellationRequested ? Cancelled : failure.Code;
            await AuditAsync(row, "file.render_failed", AuditOutcome.Failed, new()
            {
                ["attempt"] = row.Attempts,
                ["errorCode"] = code,
                ["error"] = ex is ExportException ? failure.Message : ex.GetType().Name, // our own words; a SQL text could quote data
            });
            // One automatic retry after 30 s (E1). A source that refuses the query for good (the guard, a lost right, no row
            // scope) refuses it again: that file fails at once.
            var refused = ex is ExportException { Code: ExportErrors.SourceFailed, Retryable: false };
            if (code != Cancelled && !refused && row.Attempts < 2)
            {
                LogRetry(row.Id, code, settings.JobRetryDelaySeconds);
                await store.BackToQueueAsync(row.TenantId, row.Id, CancellationToken.None);
                var next = queue.Schedule(row.TenantId, row.Id, TimeSpan.FromSeconds(settings.JobRetryDelaySeconds));
                await store.SetJobIdAsync(row.TenantId, row.Id, next, CancellationToken.None);
                return;
            }

            await FinishAsync(row, code, CancellationToken.None);
        }
        catch (OperationCanceledException)
        {
            // The host stops: back into the queue, and Hangfire runs the job again on the next start.
            await StopAsync(beating, beat);
            await store.BackToQueueAsync(row.TenantId, row.Id, CancellationToken.None);
            throw;
        }
    }

    /// <summary>Notes that the render runs, and stops it when the run was cancelled on any instance.</summary>
    private async Task BeatAsync(JobRow row, CancellationTokenSource cancel, CancellationToken ct)
    {
        var every = TimeSpan.FromMilliseconds(options.Value.JobPollMilliseconds);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(every, time, ct);
                if (await store.BeatAsync(row.TenantId, row.Id, time.GetUtcNow(), ct))
                {
                    await cancel.CancelAsync();
                    return;
                }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or RunStoreException)
        {
            // ended with the render, or the database is away for a moment: the next beat comes with the next render
        }
    }

    private static async Task StopAsync(CancellationTokenSource beating, Task beat)
    {
        await beating.CancelAsync();
        await beat;
    }

    /// <summary>The end without a file: Failed, audited, and the user is told unless they cancelled.</summary>
    private async Task FinishAsync(JobRow row, string code, CancellationToken ct)
    {
        await store.FailAsync(row.TenantId, row.Id, code, ct);
        LogFailed(row.Id, code, row.Attempts);
        await AuditAsync(row, "file.failed", AuditOutcome.Failed, new() { ["errorCode"] = code, ["attempts"] = row.Attempts });
        coordination.Signal(row.Id);
        if (await store.GetAsync(row.TenantId, row.Id, ct) is { } failed)
        {
            await HandOverAsync(failed, ct);
        }
    }

    /// <summary>
    /// Puts the result into the thread when no run takes it (UC-EXP-02 5a): the file and "Your file is ready.", or the
    /// notice that it could not be made. While a run still waits, it looks again when the run has let go.
    /// </summary>
    private async Task HandOverAsync(JobRow row, CancellationToken ct)
    {
        if (row.Handover is not null)
        {
            return;
        }

        var now = time.GetUtcNow();
        if (!await store.TryClaimAsync(row.TenantId, row.Id, "thread", now, ct))
        {
            // A run still waits for it. It takes the file or lets go; should its instance die, the job looks again.
            if (row.WaitUntil is { } until && until > now)
            {
                var later = until - now + TimeSpan.FromSeconds(1);
                queue.Schedule(row.TenantId, row.Id, later < WaitingRunRecheck ? later : WaitingRunRecheck);
            }

            return;
        }

        var parts = PartsOf(row, coordination.TextsOf(LanguageOf(row.Language)));
        if (parts.Count == 0 || await store.AppendAsync(row.TenantId, row.RunId, parts, ct))
        {
            return;
        }

        // The run has not stored its answer yet: it is ending right now.
        await store.UnclaimAsync(row.TenantId, row.Id, ct);
        if (now - row.CreatedAt < HandOverPatience)
        {
            queue.Schedule(row.TenantId, row.Id, HandOverRetry);
        }
    }

    internal static List<MessagePart> PartsOf(JobRow row, TextTemplates notices)
    {
        if (row.Status == "Ready")
        {
            var file = FileOf(row);
            return
            [
                new(notices.Get("export_ready")),
                new(null, file.EventName, JsonSerializer.Serialize(file, PartJson)) { Type = MessagePartType.Custom },
            ];
        }

        if (row.Status == "Failed" && row.ErrorCode != Cancelled)
        {
            var notice = new NoticePart(NoticeLevel.Warning, NoticeCode.ExportQueued, notices.Get("export_failed"));
            return [new(notice.Text, notice.EventName, JsonSerializer.Serialize(notice, PartJson)) { Type = MessagePartType.Custom }];
        }

        return []; // cancelled by the user, or taken out of use
    }

    internal static FilePart FileOf(JobRow row) =>
        new(row.Id, ExportFileName.FormatOf(row.Format), row.Name, row.Size, row.ExpiresAt) { RowCount = row.Rows, Truncated = row.Truncated };

    internal static ReplyLanguage LanguageOf(string tag) => tag switch
    {
        "hi" => ReplyLanguage.Hindi,
        "hi-Latn" => ReplyLanguage.Hinglish,
        _ => ReplyLanguage.English,
    };

    private static readonly JsonSerializerOptions PartJson = new(JsonSerializerDefaults.Web) { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private async Task AuditAsync(JobRow row, string type, AuditOutcome outcome, Dictionary<string, object?> payload)
    {
        payload["fileId"] = row.Id;
        payload["format"] = row.Format;
        try
        {
            await audit.WriteEventAsync(new(type, row.UserId, outcome) { TenantId = row.TenantId, RunId = row.RunId, Payload = payload }, CancellationToken.None);
        }
        catch (AuditWriteException)
        {
            LogNotAudited(row.Id, type); // the file goes on; the audit log alerts by itself
        }
    }

    [LoggerMessage(EventId = 9028, EventName = "export.job_not_audited", Level = LogLevel.Warning, Message = "The event {type} of file {fileId} was not written")]
    private partial void LogNotAudited(string fileId, string type);

    [LoggerMessage(EventId = 9021, EventName = "export.job_ready", Level = LogLevel.Information, Message = "File {fileId} is ready after {attempts} attempts")]
    private partial void LogReady(string fileId, int attempts);

    [LoggerMessage(EventId = 9022, EventName = "export.job_retry", Level = LogLevel.Warning, Message = "File {fileId} failed with {code}; one more try in {seconds} s")]
    private partial void LogRetry(string fileId, string code, int seconds);

    [LoggerMessage(EventId = 9023, EventName = "export.job_failed", Level = LogLevel.Warning, Message = "File {fileId} was not made: {code} after {attempts} attempts")]
    private partial void LogFailed(string fileId, string code, int attempts);
}

/// <summary>
/// What the job and the run that waits for it share on this instance: a signal when a file is done, and the cancel of a
/// render. Across instances both go through the row of the file, which they read every <c>Exports:JobPollMilliseconds</c>.
/// </summary>
internal sealed partial class ExportJobs(
    ExportJobStore store, Lazy<IExportQueue> queue, Core.AgentLoop.IAgentDataSource files, TimeProvider time, IOptions<ExportOptions> options, ILogger<ExportJobs> logger)
    : IPendingExports, IExportCancels
{
    private readonly ConcurrentDictionary<string, TaskCompletionSource> done = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> renders = new(StringComparer.Ordinal);

    public TextTemplates TextsOf(ReplyLanguage language) => files.Current.TextsOf(language).Notices;

    public IDisposable Register(string fileId, CancellationTokenSource cancel)
    {
        renders[fileId] = cancel;
        return new Unregister(() => renders.TryRemove(new(fileId, cancel)));
    }

    public void Signal(string fileId)
    {
        if (done.TryRemove(fileId, out var signal))
        {
            signal.TrySetResult();
        }
    }

    public async Task<IReadOnlyList<PendingOutcome>> WaitAsync(RunContext run, IReadOnlyList<ExportedFile> pending, TimeSpan longest, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(pending);
        var tenantId = run.Caller.TenantId;
        var wait = TimeSpan.FromSeconds(options.Value.InlineWaitSeconds);
        var deadline = time.GetUtcNow() + (longest < wait ? longest : wait);
        var outcomes = new List<PendingOutcome>(pending.Count);
        try
        {
            foreach (var file in pending)
            {
                outcomes.Add(await WaitForAsync(tenantId, file.Part.FileId, deadline, ct));
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The client has gone or the run was stopped: the jobs go on, and give their files to the thread [DR-0125].
            foreach (var file in pending.Skip(outcomes.Count))
            {
                await LetGoAsync(tenantId, file.Part.FileId);
            }

            throw;
        }

        return outcomes;
    }

    public async Task ReleaseAsync(RunContext run, IReadOnlyList<ExportedFile> files)
    {
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(files);
        foreach (var file in files)
        {
            await LetGoAsync(run.Caller.TenantId, file.Part.FileId);
        }
    }

    public async Task CancelRunAsync(TenantUserContext caller, RunId runId, CancellationToken ct)
    {
        foreach (var id in await store.RequestCancelAsync(caller, runId, time.GetUtcNow(), ct))
        {
            LogCancel(id, runId.Value);
            if (renders.TryGetValue(id, out var render))
            {
                await render.CancelAsync(); // on this instance at once; on another one with its next beat
            }
        }
    }

    private async Task<PendingOutcome> WaitForAsync(Guid tenantId, string id, DateTimeOffset deadline, CancellationToken ct)
    {
        var every = TimeSpan.FromMilliseconds(options.Value.JobPollMilliseconds);
        while (true)
        {
            var signal = done.GetOrAdd(id, _ => new(TaskCreationOptions.RunContinuationsAsynchronously));
            var row = await store.GetAsync(tenantId, id, ct);
            if (row is null || row.IsFinal)
            {
                return await TakeAsync(tenantId, id, row, ct);
            }

            var left = deadline - time.GetUtcNow();
            if (left <= TimeSpan.Zero)
            {
                await LetGoAsync(tenantId, id);
                return new(id, null, Failed: false); // the thread gets it (5a)
            }

            await Task.WhenAny(signal.Task, Task.Delay(left < every ? left : every, time, ct));
            ct.ThrowIfCancellationRequested();
        }
    }

    /// <summary>The run takes a file that is done, unless the thread has it already.</summary>
    private async Task<PendingOutcome> TakeAsync(Guid tenantId, string id, JobRow? row, CancellationToken ct)
    {
        if (row is null || !await store.TryClaimAsync(tenantId, id, "run", time.GetUtcNow(), ct))
        {
            return new(id, null, Failed: false);
        }

        return row.Status switch
        {
            "Ready" => new(id, new(ExportJob.FileOf(row), row.Name, row.Tier, (int)Math.Ceiling((row.ExpiresAt - row.CreatedAt).TotalDays)), Failed: false),
            "Failed" when row.ErrorCode != ExportJob.Cancelled => new(id, null, Failed: true),
            _ => new(id, null, Failed: false),
        };
    }

    /// <summary>No run waits any more; a file that was done meanwhile goes to the thread by a short job.</summary>
    private async Task LetGoAsync(Guid tenantId, string id)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            await store.StopWaitingAsync(tenantId, id, limit.Token);
            if (await store.GetAsync(tenantId, id, limit.Token) is { IsFinal: true, Handover: null })
            {
                queue.Value.Schedule(tenantId, id, TimeSpan.FromSeconds(1));
            }
        }
        catch (Exception ex) when (ex is RunStoreException or OperationCanceledException)
        {
            LogNotReleased(id, ex.GetType().Name); // the job looks again when the wait of the row has passed
        }
    }

    [LoggerMessage(EventId = 9024, EventName = "export.job_cancel", Level = LogLevel.Information, Message = "File {fileId} is cancelled with run {runId}")]
    private partial void LogCancel(string fileId, string runId);

    [LoggerMessage(EventId = 9025, EventName = "export.wait_not_released", Level = LogLevel.Warning, Message = "The wait for file {fileId} could not be ended: {error}")]
    private partial void LogNotReleased(string fileId, string error);

    private sealed class Unregister(Action action) : IDisposable
    {
        public void Dispose() => action();
    }
}
