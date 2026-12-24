using System.Diagnostics.Metrics;
using System.Globalization;
using System.Text.Json;
using Colorfly.Agent.Catalogue;
using Colorfly.Agent.Catalogue.Running;
using Colorfly.Agent.Catalogue.Specs;
using Colorfly.Agent.Core.Answers;
using Colorfly.Agent.Core.Audit;
using Colorfly.Agent.Core.Conversations;
using Colorfly.Agent.Core.Delivery;
using Colorfly.Agent.Core.Exports;
using Colorfly.Agent.Core.Jobs;
using Colorfly.Agent.Core.Language;
using Colorfly.Agent.Core.Queries;
using Colorfly.Agent.Core.Results;
using Colorfly.Agent.Core.Runs;
using Colorfly.Agent.Core.Runs.Events;
using Colorfly.Agent.Core.Schedules;
using Colorfly.Agent.Core.Scope;
using Colorfly.Agent.Core.Tenancy;
using Colorfly.Agent.Core.Text;
using Colorfly.Agent.Core.Tools;
using Colorfly.Agent.Infrastructure.Delivery;
using Colorfly.Agent.Infrastructure.Exports;
using Colorfly.Agent.Infrastructure.Queries;
using Colorfly.Agent.Infrastructure.Runs;
using Hangfire;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Colorfly.Agent.Infrastructure.Schedules;

/// <summary>
/// The job <c>RunSchedule(scheduleRunId)</c> (UC-SCH-03 steps 3-11): one occurrence, without a model. It claims the
/// occurrence, checks everything again, runs the saved query with the days of the run, makes the file and hands it to E10.
/// </summary>
internal sealed partial class ScheduleRunJob(
    ScheduleStore store,
    ScheduleService schedules,
    IScopeResolver scopes,
    ICatalogue catalogue,
    QueryRunner runner,
    Tier3Pipeline pipeline,
    IResultStore results,
    IExportService exports,
    IFileStore files,
    SqlFileIndex fileIndex,
    DeliveryStore deliveries,
    IDeliverer deliverer,
    DeliveryEvents events,
    RunRecorder recorder,
    ScheduleClock clock,
    IOptions<ScheduleOptions> options,
    IOptions<QueryOptions> queryOptions,
    IMeterFactory meters,
    ILogger<ScheduleRunJob> logger,
    ICatalogueOverrides? overrides = null)
{
    /// <summary>The counter of the runs of the chat API, with <c>scheduled = true</c> (E13 §5.4, NFR-AVAIL-004).</summary>
    private readonly Counter<long> runs = meters.Create(new MeterOptions("Colorfly.Agent")).CreateCounter<long>("colorfly.runs", "{run}", "Runs that have ended");

    /// <summary>
    /// <c>colorfly.schedule.lateness_seconds</c> (E11 §8): from the planned time to the start of the first attempt of an
    /// occurrence. The target is 2 min at p95 when healthy (E11 §9, TC-SCH-086).
    /// </summary>
    private readonly Histogram<double> lateness = meters.Create(new MeterOptions("Colorfly.Agent"))
        .CreateHistogram<double>("colorfly.schedule.lateness_seconds", "s", "Start of an occurrence after its planned time");

    private static readonly TimeSpan India = TimeSpan.FromMinutes(330);

    private static readonly JsonElement NoArguments = JsonDocument.Parse("{}").RootElement.Clone();

    [AutomaticRetry(Attempts = 0)]
    [Queue(HangfireScheduleQueue.Queue)]
    public async Task RunAsync(Guid scheduleRunId, CancellationToken ct)
    {
        var agentRunId = "sch_" + Crockford32.Random(26);
        if (await store.ClaimAsync(SystemJob.ScheduleRun, scheduleRunId, agentRunId, clock.GetUtcNow(), ct) is not { } run)
        {
            return; // another worker has it, or it is finished (FR-SCH-009)
        }

        if (run is { RetryCount: 0, StartedAt: { } started })
        {
            lateness.Record(Math.Max(0, (started - run.PlannedAt).TotalSeconds), new KeyValuePair<string, object?>("tenant_id", run.TenantId.ToString("D")));
        }

        var schedule = await store.GetAsync(run.TenantId, run.ScheduleId, ct);
        if (schedule is not { Status: ScheduleStatuses.Active })
        {
            await store.FinishAsync(run, ScheduleRunOutcomes.Cancelled, null, RunResult.None, options.Value.AutoFailAfterConsecutive, clock.GetUtcNow(), ct);
            return;
        }

        try
        {
            await RunOccurrenceAsync(schedule, run, agentRunId, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            LogFailed(schedule.Id, ex.GetType().Name);
            await FailOrRetryAsync(schedule, run, ReasonOf(ex), ct);
        }
    }

    private async Task RunOccurrenceAsync(ScheduleRow schedule, ScheduleRunRow run, string agentRunId, CancellationToken ct)
    {
        var recheck = await schedules.RecheckAsync(schedule, ct);
        if (recheck.Reason is { } reason)
        {
            await SkipAsync(schedule, run, reason, ct);
            return;
        }

        var tenant = TenantContext.ForBackgroundWork(recheck.Tenant!);
        var role = recheck.Role!;
        var resolved = await scopes.ResolveAsync(tenant, schedule.UserId, role, bypassCache: true, ct);
        if (resolved.Scope is not { } scope)
        {
            await SkipAsync(schedule, run, ScheduleReasons.ScopeUnresolved, ct);
            return;
        }

        var now = clock.GetUtcNow();
        var caller = new TenantUserContext(tenant, schedule.UserId, role, "scheduler");
        await store.InsertAgentRunAsync(agentRunId, schedule.ThreadId!, schedule.TenantId, schedule.UserId, role, InstanceOf(), now, ct);

        // From here the run is stored, and it gets its audit record however it ends (E13 §3.1, 3a).
        var ended = (Outcome: "error", Error: (string?)ScheduleReasons.Internal);
        QuerySpec? spec = null;
        try
        {
            ended = await AnswerOccurrenceAsync(schedule, run, agentRunId, tenant, caller, scope, now, saved => spec = saved, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            ended = ("error", ReasonOf(ex).Reason);
            throw;
        }
        finally
        {
            await RecordRunAsync(agentRunId, schedule.TenantId, ended.Outcome, ended.Error, schedule.Tier, spec);
            runs.Add(
                1,
                new("tenant_id", schedule.TenantId.ToString("D")),
                new("outcome", ended.Outcome),
                new("tier", schedule.Tier),
                new("client", "scheduler"),
                new("scheduled", true));
        }
    }

    /// <summary>The occurrence once its run is stored. Gives the outcome and error code of its audit record.</summary>
    private async Task<(string Outcome, string? Error)> AnswerOccurrenceAsync(
        ScheduleRow schedule, ScheduleRunRow run, string agentRunId, TenantContext tenant, TenantUserContext caller, HierarchyScope scope, DateTimeOffset now,
        Action<QuerySpec> saved, CancellationToken ct)
    {
        var context = new RunContext(new RunId(agentRunId), schedule.ThreadId!, caller, now);
        context.SetScope(scope);
        var language = DeliveryService.LanguageOf(schedule.Language);

        // Relative days are worked out again for the day of the occurrence (FR-SCH-007).
        var today = DateOnly.FromDateTime(run.PlannedAt.ToOffset(India).DateTime);
        var toolCall = new ToolCall(context, NoArguments, "", today, language, null);
        var spec = JsonSerializer.Deserialize<QuerySpec>(schedule.SpecJson, QuerySpecJson.Options)!;
        saved(spec);
        DataAnswer answer;
        try
        {
            answer = await QueryAsync(toolCall, spec, schedule, ct);
        }
        catch (Exception ex) when (ex is SpecException or TimeRangeException)
        {
            await SkipAsync(schedule, run, ScheduleReasons.SpecInvalid, ct);
            return ("error", ScheduleReasons.SpecInvalid);
        }

        await results.SaveAnswerAsync(caller, answer, ct);
        var content = new DeliveryContent(
            schedule.Title,
            schedule.Interpretation,
            schedule.Tier,
            answer.View.RowCount,
            answer.ShownPeriod is { } period ? PeriodText(period.From, period.To) : null,
            tenant.DisplayName,
            Narrative: null);
        string? fileId = null;
        if (answer.IsEmpty)
        {
            // FR-SCH-011: a message that says so, never an empty file.
            content = content with { Rows = 0 };
        }
        else
        {
            // Masked by the role recorded on the schedule and the tenant policy of now (E15 §3.4 9a); WhatsApp masks unless the
            // tenant has opted in (DR-0131).
            var forceMask = schedule.Channel == Channels.WhatsApp && !tenant.Settings.Delivery.WhatsAppAllowPii;
            var file = await exports.CreateAsync(toolCall, answer.Spec.ResultHandle!, ScheduleService.FormatOf(schedule.Format), includeChart: true, forceMask, ct);
            fileId = file.Part.FileId;
            if (schedule.Channel == Channels.Email)
            {
                content = content with
                {
                    Preview = await exports.PreviewAsync(toolCall, answer.Spec.ResultHandle!, EmailRules.PreviewRows, EmailRules.PreviewColumns, ct),
                };
            }
            if (await store.GetAsync(schedule.TenantId, schedule.Id, ct) is not { Status: ScheduleStatuses.Active })
            {
                // Stopped while the file was made: nothing is sent (E11 §8.2).
                if (await deliveries.GetFileAsync(AgentDbScope.Tenant(schedule.TenantId), fileId, ct) is { } stored)
                {
                    files.Delete(stored.StorageRef);
                    await fileIndex.DiscardAsync(schedule.TenantId, stored.Id, ct); // no row may say Ready without its bytes (TC-SCH-058)
                }

                await store.FinishAsync(run, ScheduleRunOutcomes.Cancelled, null, new(answer.View.RowCount, answer.View.Truncated, null, null), options.Value.AutoFailAfterConsecutive, clock.GetUtcNow(), ct);
                return ("cancelled", null);
            }
        }

        var delivery = await deliverer.DeliverScheduledAsync(
            new(schedule.TenantId, schedule.UserId, schedule.Id, run.Id, schedule.Channel, schedule.RecipientRef, fileId, content, language) { RunId = schedule.RunId },
            ct);
        var outcome = fileId is null ? ScheduleRunOutcomes.NoData : ScheduleRunOutcomes.Delivered;
        var failedNow = await store.FinishAsync(
            run, outcome, delivery.Status == DeliveryStatus.Cancelled ? delivery.Reason : null, new(answer.View.RowCount, answer.View.Truncated, fileId, delivery.DeliveryId),
            options.Value.AutoFailAfterConsecutive, clock.GetUtcNow(), ct);
        if (fileId is null)
        {
            await schedules.NoticeAsync(schedule, NoticeCode.ScheduleNoData, $"Your scheduled report '{schedule.Title}' had no data for {content.Period ?? "its period"}, so no file was sent.", ct);
        }
        else if (answer.View.Truncated)
        {
            // E11 §4 7a: the file has the first rows up to the export cap (FR-EXP-006).
            var cap = IndianFormatter.Number(queryOptions.Value.CapOf(QueryPurpose.Schedule));
            await schedules.NoticeAsync(schedule, NoticeCode.Truncated, $"Your scheduled report '{schedule.Title}' was truncated at {cap} rows; there are more.", ct);
        }

        await AuditRunAsync(schedule, run, outcome, null, answer.View.RowCount, ct, delivery.DeliveryId, fileId);
        if (failedNow)
        {
            await FailedScheduleAsync(schedule, ct);
        }

        return ("answered", null);
    }

    /// <summary>The audit record of the run of an occurrence; a failure to write it is logged and does not fail the occurrence.</summary>
    private async Task RecordRunAsync(string agentRunId, Guid tenantId, string outcome, string? error, int tier, QuerySpec? spec)
    {
        try
        {
            await recorder.WriteScheduledAsync(new RunId(agentRunId), tenantId, outcome, clock.GetUtcNow(), tier, spec, error, CancellationToken.None);
        }
        catch (AuditWriteException ex)
        {
            LogNotAudited(agentRunId, ex.Message);
        }
    }

    /// <summary>The saved query with the days of the run; SQL of Tier 3 goes through every check again (BR-SQL-E07-12).</summary>
    private async Task<DataAnswer> QueryAsync(ToolCall toolCall, QuerySpec saved, ScheduleRow schedule, CancellationToken ct)
    {
        if (saved.Kind == SpecKind.Sql)
        {
            var outcome = await pipeline.RunAsync(toolCall.Run, saved.Sql!, QueryPurpose.Export, attempt: 1, ct);
            return outcome.Result is { } stored
                ? new DataAnswer(saved with { ResultHandle = stored.Handle }, stored.ModelView, new(schedule.Title, [], [], []))
                : throw new ScheduleRunException(ReasonOfTier3(outcome.Failure!.Code));
        }

        // An entry the tenant has switched off is unknown now, and the occurrence fails with SPEC_INVALID (E14 §3.3).
        var view = await catalogue.ViewAsync(overrides, toolCall.Run.Caller, ct);
        var spec = new SpecChecker(view).Check(saved with { ResultHandle = null });
        var range = spec.TimeRange is { Preset: not TimePreset.Custom } relative ? new TimeRange(relative.Preset, relative.N) : null;
        var periods = await runner.PeriodsOfAsync(toolCall, view, spec, range, ct);
        if (periods?.Shown() is { } period)
        {
            spec = spec with { TimeRange = period };
        }

        var result = await runner.RunAsync(toolCall, view, spec, periods, patched: null, ct, queryOptions.Value.CapOf(QueryPurpose.Schedule));
        return result.Data ?? throw new ScheduleRunException(ScheduleReasons.QueryRejected);
    }

    /// <summary>
    /// The saved SQL no longer passes the guard or the dry run (a column was dropped or renamed): the spec is invalid, the
    /// occurrence is skipped and not tried again (E11 §3.3 5a, AC-E11-09). A timeout is transient (FR-SCH-007).
    /// </summary>
    private static string ReasonOfTier3(string code) => code switch
    {
        Tier3Errors.Parse or Tier3Errors.Policy or Tier3Errors.DryRun => ScheduleReasons.SpecInvalid,
        _ when code.Contains("TIMEOUT", StringComparison.Ordinal) => ScheduleReasons.QueryTimeout,
        _ => ScheduleReasons.QueryRejected,
    };

    private async Task SkipAsync(ScheduleRow schedule, ScheduleRunRow run, string reason, CancellationToken ct)
    {
        var failedNow = await store.FinishAsync(run, ScheduleRunOutcomes.Skipped, reason, RunResult.None, options.Value.AutoFailAfterConsecutive, clock.GetUtcNow(), ct);
        await schedules.NoticeAsync(schedule, NoticeCode.ScheduleSkipped, $"Your scheduled report '{schedule.Title}' was not sent on {DayOf(run.PlannedAt)}: {TextOf(reason)}", ct);
        await events.AlertAsync("schedule_skipped", schedule.TenantId, reason, ct);
        await AuditRunAsync(schedule, run, ScheduleRunOutcomes.Skipped, reason, null, ct);
        if (failedNow)
        {
            await FailedScheduleAsync(schedule, ct);
        }
    }

    /// <summary>Transient failures wait 5, 15 and 45 minutes; after that the occurrence has failed (BR-SCH-E11-13).</summary>
    private async Task FailOrRetryAsync(ScheduleRow schedule, ScheduleRunRow run, (string Reason, bool Transient) failure, CancellationToken ct)
    {
        var delays = options.Value.Delays;
        var now = clock.GetUtcNow();
        if (failure.Transient && run.RetryCount < delays.Count)
        {
            await store.RetryAsync(run.TenantId, run.Id, failure.Reason, now + delays[run.RetryCount], ct);
            return;
        }

        var outcome = failure.Transient ? ScheduleRunOutcomes.Failed : ScheduleRunOutcomes.Skipped;
        var failedNow = await store.FinishAsync(run, outcome, failure.Reason, RunResult.None, options.Value.AutoFailAfterConsecutive, now, ct);
        await schedules.NoticeAsync(
            schedule,
            outcome == ScheduleRunOutcomes.Failed ? NoticeCode.ScheduleFailed : NoticeCode.ScheduleSkipped,
            $"Your scheduled report '{schedule.Title}' could not be sent on {DayOf(run.PlannedAt)}: {TextOf(failure.Reason)}",
            ct);
        await events.AlertAsync(outcome == ScheduleRunOutcomes.Failed ? "schedule_failed" : "schedule_skipped", schedule.TenantId, failure.Reason, ct);
        await AuditRunAsync(schedule, run, outcome, failure.Reason, null, ct);
        if (failedNow)
        {
            await FailedScheduleAsync(schedule, ct);
        }
    }

    private async Task FailedScheduleAsync(ScheduleRow schedule, CancellationToken ct)
    {
        await schedules.NoticeAsync(
            schedule,
            NoticeCode.ScheduleFailed,
            $"Your scheduled report '{schedule.Title}' has stopped after {options.Value.AutoFailAfterConsecutive} runs in a row could not be sent. Ask for it again when the problem is solved.",
            ct);
        await events.AlertAsync("schedule_auto_failed", schedule.TenantId, schedule.Id.ToString("D"), ct);
        await events.AuditAsync("schedule.failed", schedule.TenantId, "scheduler", schedule.RunId, new() { ["scheduleId"] = schedule.Id }, ct);
    }

    /// <summary>The audit event of an occurrence (E11 §8.3): its times, outcome, catalogue version, rows, file and delivery, no model.</summary>
    private Task AuditRunAsync(
        ScheduleRow schedule, ScheduleRunRow run, string outcome, string? reason, long? rows, CancellationToken ct, Guid? deliveryId = null, string? fileId = null) =>
        events.AuditAsync("schedule.run", schedule.TenantId, "scheduler", schedule.RunId, new()
        {
            ["scheduleId"] = schedule.Id,
            ["scheduleRunId"] = run.Id,
            ["plannedAt"] = run.PlannedAt,
            ["startedAt"] = run.StartedAt,
            ["finishedAt"] = clock.GetUtcNow(),
            ["catalogueVersion"] = catalogue.Current.Version,
            ["deliveryId"] = deliveryId,
            ["fileId"] = fileId,
            ["outcome"] = outcome,
            ["reasonCode"] = reason,
            ["rowCount"] = rows,
            ["llmCalls"] = 0,
            ["tokens"] = 0,
        }, ct);

    private static (string Reason, bool Transient) ReasonOf(Exception ex) => ex switch
    {
        ScheduleRunException run => (run.Reason, run.Reason is ScheduleReasons.QueryTimeout),
        TenantDbUnavailableException => (ScheduleReasons.TenantDbUnavailable, true),
        QueryFailedException { Failure: QueryFailure.Timeout } => (ScheduleReasons.QueryTimeout, true),
        QueryFailedException => (ScheduleReasons.QueryRejected, false),
        ExportException { Code: ExportErrors.NoData } => (ScheduleReasons.QueryRejected, false),
        ExportException => (ScheduleReasons.RenderFailed, true),
        DeliveryException => (ScheduleReasons.ContactUnverified, false),
        _ => (ScheduleReasons.Internal, true),
    };

    private static string TextOf(string reason) => reason switch
    {
        ScheduleReasons.TenantDisabled => "reports are switched off for your company.",
        ScheduleReasons.UserInactive => "your access is blocked.",
        ScheduleReasons.ReportNotAllowed => "this report is no longer available for your role.",
        ScheduleReasons.Tier3Disabled => "queries written as SQL are no longer allowed for you.",
        ScheduleReasons.ContactUnverified => "your contact is not verified or not active.",
        ScheduleReasons.NotOptedIn => "you have not agreed to get reports on WhatsApp.",
        ScheduleReasons.ScopeUnresolved => "your area in the dealer mapping could not be found.",
        ScheduleReasons.SpecInvalid => "the report has changed and cannot be run as saved.",
        ScheduleReasons.TenantDbUnavailable => "the sales data could not be reached.",
        ScheduleReasons.QueryTimeout => "the query took too long.",
        ScheduleReasons.RenderFailed => "the file could not be made.",
        _ => "something went wrong on our side.",
    };

    private static string DayOf(DateTimeOffset at) => IndianFormatter.Date(DateOnly.FromDateTime(at.ToOffset(India).DateTime));

    private static string PeriodText(DateOnly from, DateOnly to) =>
        from == to ? IndianFormatter.Date(from) : $"{IndianFormatter.Date(from)} to {IndianFormatter.Date(to)}";

    private static string InstanceOf()
    {
        var name = $"colorfly-{Environment.MachineName}";
        return name.Length <= 64 ? name : name[..64];
    }

    [LoggerMessage(EventId = 11101, EventName = "schedules.run_failed", Level = LogLevel.Warning, Message = "An occurrence of schedule {scheduleId} failed: {error}")]
    private partial void LogFailed(Guid scheduleId, string error);

    [LoggerMessage(EventId = 11110, EventName = "schedules.run_not_audited", Level = LogLevel.Error, Message = "The audit record of the scheduled run {runId} was not stored: {error}")]
    private partial void LogNotAudited(string runId, string error);
}

/// <summary>A failure of an occurrence with its reason code.</summary>
internal sealed class ScheduleRunException(string reason) : Exception(reason)
{
    public string Reason { get; } = reason;
}

/// <summary>Gives occurrences to the workers.</summary>
internal interface IScheduleQueue
{
    void Enqueue(Guid scheduleRunId);
}

/// <summary>Hangfire on the agent database, queue <c>schedules</c>. Retries are the dispatcher's (BR-SCH-E11-13).</summary>
internal sealed class HangfireScheduleQueue(Lazy<JobStorage> storage) : IScheduleQueue
{
    public const string Queue = "schedules";

    private readonly Lazy<BackgroundJobClient> client = new(() => new(storage.Value));

    public void Enqueue(Guid scheduleRunId) =>
        client.Value.Create(Hangfire.Common.Job.FromExpression<ScheduleRunJob>(job => job.RunAsync(scheduleRunId, CancellationToken.None), Queue), new Hangfire.States.EnqueuedState(Queue));
}

/// <summary>
/// The tick of UC-SCH-03 steps 1-2, every minute: expires Drafts, records due occurrences (one per schedule, the
/// others Missed, BR-SCH-E11-08), and gives them and due retries to the queue.
/// </summary>
internal sealed class ScheduleDispatcher(ScheduleStore store, ScheduleService schedules, IScheduleQueue queue, ScheduleClock clock, IOptions<ScheduleOptions> options)
{
    public async Task<int> TickAsync(CancellationToken ct)
    {
        var settings = options.Value;
        if (!settings.Enabled)
        {
            return 0;
        }

        await schedules.ExpireDraftsAsync(SystemJob.ScheduleDispatch, ct);
        var now = clock.GetUtcNow();
        var planned = await store.DispatchAsync(SystemJob.ScheduleDispatch, now, settings.DispatcherBatchSize, due => PlanOf(due, now, settings), ct);
        foreach (var id in planned)
        {
            queue.Enqueue(id);
        }

        var waiting = await store.TakeWaitingAsync(SystemJob.ScheduleDispatch, clock.GetUtcNow(), ct);
        foreach (var id in waiting.Except(planned))
        {
            queue.Enqueue(id);
        }

        return planned.Count;
    }

    /// <summary>The newest due occurrence runs when it is inside the misfire window; all others are Missed.</summary>
    internal static DispatchPlan PlanOf(DueSchedule due, DateTimeOffset now, ScheduleOptions settings)
    {
        var occurrences = Recurrence.Between(due.Rrule, due.Tz, due.NextRunAt, now, 500).ToList();
        if (occurrences.Count == 0)
        {
            occurrences.Add(due.NextRunAt);
        }

        var newest = occurrences[^1];
        DateTimeOffset? planned = now - newest <= settings.MisfireWindow ? newest : null;
        var missed = planned is null ? occurrences : occurrences[..^1];
        var next = Recurrence.Next(due.Rrule, due.Tz, now, 1);
        var failed = missed.Count > 0 && due.ConsecutiveFailures + missed.Count >= settings.AutoFailAfterConsecutive;
        return new(missed, failed ? null : planned, next.Count > 0 ? next[0] : null, failed);
    }
}

internal static partial class ScheduleLog
{
    [LoggerMessage(EventId = 11102, EventName = "schedules.server_started", Level = LogLevel.Information, Message = "The schedule queue runs with {workers} workers")]
    public static partial void Started(ILogger logger, int workers);

    [LoggerMessage(EventId = 11103, EventName = "schedules.server_failed", Level = LogLevel.Error, Message = "The schedule queue could not start: {error}")]
    public static partial void ServerFailed(ILogger logger, string error);

    [LoggerMessage(EventId = 11104, EventName = "schedules.tick_failed", Level = LogLevel.Warning, Message = "A tick of the schedules failed: {error}")]
    public static partial void TickFailed(ILogger logger, string error);

    [LoggerMessage(EventId = 11107, EventName = "schedules.pause_sync_failed", Level = LogLevel.Warning, Message = "A run of the pause sync failed: {error}")]
    public static partial void PauseSyncFailed(ILogger logger, string error);
}
