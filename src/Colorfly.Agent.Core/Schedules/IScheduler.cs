using Colorfly.Agent.Core.Runs;
using Colorfly.Agent.Core.Runs.Events;
using Colorfly.Agent.Core.Tools;

namespace Colorfly.Agent.Core.Schedules;

/// <summary>
/// Schedules of reports (E11): the model only proposes, the user's approval activates, and every occurrence runs the saved
/// query again without a model.
/// </summary>
public interface IScheduler : ISchedulePauses
{
    /// <summary>Checks a <c>propose_schedule</c> call and stores a Draft with its card. Nothing runs before the approval.</summary>
    /// <exception cref="ScheduleException">A tool error for the model.</exception>
    Task<ConfirmationPart> ProposeAsync(ToolCall toolCall, ScheduleProposal proposal, CancellationToken ct);

    /// <summary>Checks a <c>propose_stop_schedule</c> call and stores a card of kind <c>stopSchedule</c>.</summary>
    /// <exception cref="ScheduleException">NOT_FOUND or ALREADY_STOPPED.</exception>
    Task<ConfirmationPart> ProposeStopAsync(ToolCall toolCall, IReadOnlyList<Guid> scheduleIds, CancellationToken ct);

    /// <summary>
    /// The decision on a card of kind <c>schedule</c> or <c>stopSchedule</c>. Null when the card is of another kind (E10
    /// decides it). The same decision again gives the same answer.
    /// </summary>
    /// <exception cref="Conversations.NotFoundException">Unknown, or of another user or tenant.</exception>
    /// <exception cref="Delivery.ConfirmationException">Expired, or decided the other way.</exception>
    Task<ScheduleDecision?> DecideAsync(TenantUserContext caller, string confirmationId, bool approve, CancellationToken ct);

    /// <summary>The caller's Active, Paused and Failed schedules, and the Stopped ones when asked.</summary>
    Task<IReadOnlyList<ScheduleView>> ListAsync(TenantUserContext caller, bool includeStopped, CancellationToken ct);

    /// <summary>One schedule of the caller with its last 10 runs, newest first; null for anything else.</summary>
    Task<ScheduleDetail?> GetAsync(TenantUserContext caller, Guid scheduleId, CancellationToken ct);

    /// <summary><c>DELETE /v1/schedules/{id}</c>: stops at once. False for a schedule that is not the caller's.</summary>
    Task<bool> StopAsync(TenantUserContext caller, Guid scheduleId, CancellationToken ct);
}

/// <summary>What the model asks for in <c>propose_schedule</c> (E11 §5.2).</summary>
/// <param name="SpecSource"><c>last_query</c> or <c>report</c>.</param>
/// <param name="ReportId">For <c>report</c>.</param>
/// <param name="Parameters">For <c>report</c>.</param>
/// <param name="Recurrence">The parts of the recurrence; the server writes the RRULE.</param>
/// <param name="Format">Null for xlsx.</param>
/// <param name="Channel"><c>email</c> or <c>whatsapp</c>.</param>
public sealed record ScheduleProposal(
    string SpecSource, string? ReportId, IReadOnlyDictionary<string, string> Parameters, RecurrenceArgs Recurrence, FileFormat? Format, string Channel);

/// <summary>The recurrence as the model states it.</summary>
/// <param name="Freq"><c>daily</c>, <c>weekly</c> or <c>monthly</c>; anything else is refused.</param>
/// <param name="ByDay"><c>MO</c>…<c>SU</c>; for monthly also <c>1MO</c>…<c>4MO</c> and <c>-1FR</c>.</param>
/// <param name="ByMonthDay">1-31 or -1.</param>
/// <param name="Hour">0-23 in India; null for the time word or the morning.</param>
/// <param name="Minute">One of the allowed minutes.</param>
/// <param name="TimeWord"><c>morning</c> or <c>evening</c>.</param>
public sealed record RecurrenceArgs(string Freq, IReadOnlyList<string> ByDay, IReadOnlyList<int> ByMonthDay, int? Hour, int? Minute, string? TimeWord)
{
    /// <summary>Every n-th period; only 1 is possible (DR-0136).</summary>
    public int Interval { get; init; } = 1;
}

/// <param name="ConfirmationId">The card.</param>
/// <param name="Status">Status of the schedule after the decision: <c>Active</c>, <c>Draft</c> or <c>Stopped</c> (E11 §5.1).</param>
/// <param name="ScheduleId">The schedule; the first one for a card that stops several.</param>
/// <param name="NextRunAt">For an active schedule.</param>
/// <param name="Reason">Why the Draft was not activated.</param>
/// <param name="Message">Plain text for the user.</param>
public sealed record ScheduleDecision(string ConfirmationId, string Status, Guid? ScheduleId, DateTimeOffset? NextRunAt, string? Reason, string Message);

/// <summary><c>ScheduleView</c> of E11 §5.1.</summary>
public sealed record ScheduleView(
    Guid Id, string Title, string? Interpretation, int Tier, string RecurrenceText, string Rrule, string Tz, DateTimeOffset? NextRunAt, string Format,
    string Channel, string RecipientMasked, string Status, string? PauseReason, string? StopReason, DateTimeOffset CreatedAt, ScheduleLastRun? LastRun);

/// <param name="PlannedAt">The occurrence.</param>
/// <param name="Outcome">Outcome of the run.</param>
/// <param name="DeliveryStatus">Status of its delivery, if any.</param>
public sealed record ScheduleLastRun(DateTimeOffset PlannedAt, string Outcome, string? DeliveryStatus);

/// <param name="View">The schedule.</param>
/// <param name="LastRuns">At most 10, newest first.</param>
public sealed record ScheduleDetail(ScheduleView View, IReadOnlyList<ScheduleRunView> LastRuns);

public sealed record ScheduleRunView(DateTimeOffset PlannedAt, DateTimeOffset? StartedAt, string Outcome, string? ReasonCode, int? RowCount, string? DeliveryStatus);

/// <summary>A tool error of the schedule tools, one of <see cref="ScheduleErrors"/>.</summary>
public sealed class ScheduleException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;

    /// <summary>Whether another call in the same run makes sense.</summary>
    public bool Retryable { get; init; }

    /// <summary>The field of the arguments that is wrong.</summary>
    public string? Path { get; init; }
}

/// <summary>Tool errors of E11 §5.2.</summary>
public static class ScheduleErrors
{
    public const string RruleUnsupported = "RRULE_UNSUPPORTED";
    public const string FrequencyTooHigh = "FREQUENCY_TOO_HIGH";
    public const string LimitReached = "LIMIT_REACHED";
    public const string NoVerifiedContact = "NO_VERIFIED_CONTACT";
    public const string NotOptedIn = "NOT_OPTED_IN";
    public const string SpecNotSchedulable = "SPEC_NOT_SCHEDULABLE";
    public const string ChannelDisabled = "CHANNEL_DISABLED";
    public const string FormatUnavailable = "EXPORT_FORMAT_UNAVAILABLE";
    public const string NotFound = "NOT_FOUND";
    public const string AlreadyStopped = "ALREADY_STOPPED";
}

/// <summary>States of a schedule (E11 §8.1).</summary>
public static class ScheduleStatuses
{
    public const string Draft = "Draft";
    public const string Active = "Active";
    public const string Paused = "Paused";
    public const string Stopped = "Stopped";
    public const string Failed = "Failed";
}

/// <summary><c>schedule.stop_reason</c>.</summary>
public static class StopReasons
{
    public const string Rejected = "rejected";
    public const string DraftExpired = "draft_expired";
    public const string Superseded = "superseded";
    public const string UserChat = "user_chat";
    public const string UserRest = "user_rest";
    public const string Unsubscribed = "unsubscribed";
    public const string OptedOut = "opted_out";
}

/// <summary><c>schedule_run.outcome</c> (E11 §8.1).</summary>
public static class ScheduleRunOutcomes
{
    public const string Planned = "Planned";
    public const string Running = "Running";
    public const string Retrying = "Retrying";
    public const string Delivered = "Delivered";
    public const string NoData = "NoData";
    public const string Skipped = "Skipped";
    public const string Failed = "Failed";
    public const string Missed = "Missed";
    public const string Cancelled = "Cancelled";
}

/// <summary><c>schedule_run.reason_code</c> (E11 §5.3), in the order of the re-check where they belong to it (BR-SCH-E11-11).</summary>
public static class ScheduleReasons
{
    public const string TenantDisabled = "TENANT_DISABLED";
    public const string UserInactive = "USER_INACTIVE";
    public const string ReportNotAllowed = "REPORT_NOT_ALLOWED";
    public const string Tier3Disabled = "TIER3_DISABLED";
    public const string ContactUnverified = "CONTACT_UNVERIFIED";
    public const string NotOptedIn = "NOT_OPTED_IN";
    public const string Unsubscribed = "UNSUBSCRIBED";
    public const string ScopeUnresolved = "SCOPE_UNRESOLVED";
    public const string SpecInvalid = "SPEC_INVALID";
    public const string TenantDbUnavailable = "TENANT_DB_UNAVAILABLE";
    public const string QueryTimeout = "QUERY_TIMEOUT";
    public const string QueryRejected = "QUERY_REJECTED";
    public const string RenderFailed = "RENDER_FAILED";
    public const string MisfireWindowExceeded = "MISFIRE_WINDOW_EXCEEDED";
    public const string SupersededByNext = "SUPERSEDED_BY_NEXT";
    public const string Internal = "INTERNAL";
}
