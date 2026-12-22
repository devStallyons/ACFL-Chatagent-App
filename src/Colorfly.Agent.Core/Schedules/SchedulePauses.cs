namespace Colorfly.Agent.Core.Schedules;

/// <summary>What pauses schedules without their owner (E11 §3.5). A new pause names the first cause that holds, in this order.</summary>
public enum PauseCause
{
    /// <summary>The tenant is not Enabled (FR-TEN-010).</summary>
    TenantDisabled,

    /// <summary>The owner is blocked: <c>tenant_user.status = Blocked</c> (FR-ADM-009).</summary>
    UserBlocked,

    /// <summary>The WhatsApp template the schedule sends with is paused or recategorised (FR-DLV-014).</summary>
    TemplatePaused,
}

/// <summary><c>schedule.pause_reason</c> of the causes of §3.5.</summary>
public static class PauseReasons
{
    public const string TenantDisabled = "tenant_disabled";
    public const string UserBlocked = "user_blocked";
    public const string TemplatePaused = "template_paused";

    public static IReadOnlyList<string> All { get; } = [TenantDisabled, UserBlocked, TemplatePaused];

    public static string Of(PauseCause cause) => cause switch
    {
        PauseCause.TenantDisabled => TenantDisabled,
        PauseCause.UserBlocked => UserBlocked,
        PauseCause.TemplatePaused => TemplatePaused,
        _ => throw new ArgumentOutOfRangeException(nameof(cause)),
    };

    /// <summary>The cause of a reason; null for a reason that no cause of §3.5 has set.</summary>
    public static PauseCause? CauseOf(string? reason) => reason switch
    {
        TenantDisabled => PauseCause.TenantDisabled,
        UserBlocked => PauseCause.UserBlocked,
        TemplatePaused => PauseCause.TemplatePaused,
        _ => null,
    };
}

public enum PauseAction
{
    None,

    /// <summary>Active → Paused, or Paused for another cause, with <see cref="PauseStep.Cause"/>; audit <c>schedule.paused</c>.</summary>
    Pause,

    /// <summary>Paused → Active with the next occurrence after now; audit <c>schedule.resumed</c>.</summary>
    Resume,
}

/// <summary>What the pause sync does with one schedule.</summary>
/// <param name="Action">The change.</param>
/// <param name="Cause">For <see cref="PauseAction.Pause"/>: the cause to record.</param>
public readonly record struct PauseStep(PauseAction Action, PauseCause? Cause = null)
{
    /// <summary>
    /// The rule of §3.5: an Active schedule is paused when a cause holds. A schedule Paused by a cause stays Paused while
    /// that cause holds, whatever else clears; when it has cleared it resumes, unless another cause holds, which then
    /// becomes its reason. Draft, Stopped, Failed and a Paused schedule with any other reason are never touched.
    /// </summary>
    /// <param name="status">Status of the schedule.</param>
    /// <param name="pauseReason">Its <c>pause_reason</c>.</param>
    /// <param name="causes">The causes that hold for it now.</param>
    public static PauseStep Decide(string status, string? pauseReason, IReadOnlyCollection<PauseCause> causes)
    {
        ArgumentNullException.ThrowIfNull(causes);
        PauseCause? first = causes.Count == 0 ? null : causes.Min();
        switch (status)
        {
            case ScheduleStatuses.Active:
                return first is { } cause ? new(PauseAction.Pause, cause) : new(PauseAction.None);
            case ScheduleStatuses.Paused when PauseReasons.CauseOf(pauseReason) is { } own:
                if (causes.Contains(own))
                {
                    return new(PauseAction.None);
                }

                return first is { } other ? new(PauseAction.Pause, other) : new(PauseAction.Resume);
            default:
                return new(PauseAction.None);
        }
    }
}

/// <summary>
/// Pauses and resumes schedules for a cause of §3.5 at once, on the event (E11 §5 <c>IScheduler</c>). The minute job
/// <c>schedule-pause-sync</c> does the same for every cause; both are idempotent. Without schedules (the admin CLI) it
/// does nothing, and the minute job of the service catches up within 60 s.
/// </summary>
public interface ISchedulePauses
{
    /// <summary>The cause has started to hold: the Active schedules it concerns are Paused.</summary>
    /// <param name="cause">The cause.</param>
    /// <param name="tenantId">The tenant; <see cref="Guid.Empty"/> for every tenant (a template belongs to the platform number).</param>
    /// <param name="userId">For <see cref="PauseCause.UserBlocked"/>: the user.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The schedules changed.</returns>
    Task<int> PauseForAsync(PauseCause cause, Guid tenantId, string? userId, CancellationToken ct);

    /// <summary>The cause has cleared: the schedules Paused for it, and for no cause that still holds, are Active again.</summary>
    /// <inheritdoc cref="PauseForAsync"/>
    Task<int> ResumeForAsync(PauseCause cause, Guid tenantId, string? userId, CancellationToken ct);
}
