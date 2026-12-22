using Colorfly.Agent.Core.Delivery;
using Colorfly.Agent.Core.Jobs;
using Colorfly.Agent.Core.Schedules;
using Colorfly.Agent.Core.Tenancy;
using Colorfly.Agent.Infrastructure.Delivery;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Colorfly.Agent.Infrastructure.Schedules;

/// <summary>
/// System-driven pause and resume (E11 §3.5), job <c>schedule-pause-sync</c>: every minute on the dispatcher instance,
/// and at once on the events of this process (a tenant status change in the registry, a template paused by Meta, a send
/// or the daily sync, a template resumed). Each run reads the causes that hold now (tenant status in the registry,
/// <c>tenant_user.status</c>, <c>wa_template.paused</c>) and applies <see cref="PauseStep.Decide"/>; a change is written
/// only when the schedule is still as read, so runs on several instances and repeated runs change and audit it once.
/// </summary>
internal sealed partial class SchedulePauseSync(
    ScheduleStore store,
    DeliveryStore deliveries,
    DeliveryEvents events,
    ITenantRegistry registry,
    ScheduleClock clock,
    IOptions<ScheduleOptions> options,
    ILogger<SchedulePauseSync> logger) : ISchedulePauses, ITenantChangeListener
{
    /// <summary>The minute job: every cause, every tenant of the registry.</summary>
    /// <returns>The schedules changed.</returns>
    public Task<int> SyncAsync(CancellationToken ct) => ApplyAsync(null, null, ct);

    /// <inheritdoc/>
    /// <remarks>The causes are read again rather than taken from the call, so that a late or repeated event changes nothing wrong.</remarks>
    public Task<int> PauseForAsync(PauseCause cause, Guid tenantId, string? userId, CancellationToken ct) => ApplyFor(cause, tenantId, userId, ct);

    /// <inheritdoc/>
    public Task<int> ResumeForAsync(PauseCause cause, Guid tenantId, string? userId, CancellationToken ct) => ApplyFor(cause, tenantId, userId, ct);

    /// <summary>The registry has a new status of a tenant: its schedules are paused or resumed in the background.</summary>
    void ITenantChangeListener.OnStatusChanged(TenantStatusChanged change)
    {
        if (!options.Value.Enabled || !options.Value.PauseSync || (change.From == TenantStatus.Enabled) == (change.To == TenantStatus.Enabled))
        {
            return;
        }

        // Listeners must not block the refresh of the registry.
        _ = Task.Run(async () =>
        {
            try
            {
                await (change.To == TenantStatus.Enabled
                    ? ResumeForAsync(PauseCause.TenantDisabled, change.TenantId, null, CancellationToken.None)
                    : PauseForAsync(PauseCause.TenantDisabled, change.TenantId, null, CancellationToken.None));
            }
            catch (Exception ex)
            {
                LogEventFailed(change.TenantId, ex.GetType().Name); // the minute job tries again
            }
        });
    }

    private Task<int> ApplyFor(PauseCause cause, Guid tenantId, string? userId, CancellationToken ct) => cause switch
    {
        PauseCause.TenantDisabled => ApplyAsync(tenantId, null, ct),
        PauseCause.UserBlocked => ApplyAsync(tenantId, userId, ct),
        _ => ApplyAsync(tenantId == Guid.Empty ? null : tenantId, null, ct), // a template is used by every tenant
    };

    private async Task<int> ApplyAsync(Guid? tenantId, string? userId, CancellationToken ct)
    {
        var settings = options.Value;
        if (!settings.Enabled || !settings.PauseSync || registry.Generation == 0)
        {
            return 0; // without a registry every tenant would look disabled
        }

        var candidates = await store.PauseCandidatesAsync(SystemJob.SchedulePauseSync, tenantId, userId, ct);
        if (candidates.Count == 0)
        {
            return 0;
        }

        var pausedTemplates = (await deliveries.ListTemplatesAsync(ct)).Where(template => template.Paused).Select(template => (template.Name, template.Language)).ToHashSet();
        var changed = 0;
        foreach (var schedule in candidates)
        {
            // A tenant the registry does not know is left alone: deleted for good, or not this registry's.
            if (!registry.TryGetById(schedule.TenantId, out var tenant))
            {
                continue;
            }

            var causes = new List<PauseCause>(3);
            if (tenant.Status != TenantStatus.Enabled)
            {
                causes.Add(PauseCause.TenantDisabled);
            }

            if (schedule.UserBlocked)
            {
                causes.Add(PauseCause.UserBlocked);
            }

            if (schedule.Channel == Channels.WhatsApp && pausedTemplates.Contains(TemplateOf(schedule, tenant)))
            {
                causes.Add(PauseCause.TemplatePaused);
            }

            var step = PauseStep.Decide(schedule.Status, schedule.PauseReason, causes);
            var now = clock.GetUtcNow();
            if (step is { Action: PauseAction.Pause, Cause: { } cause })
            {
                var reason = PauseReasons.Of(cause);
                if (await store.PauseAsync(schedule, reason, now, ct))
                {
                    changed++;
                    await events.AuditAsync("schedule.paused", schedule.TenantId, "system", schedule.RunId, new()
                    {
                        ["scheduleId"] = schedule.Id,
                        ["pauseReason"] = reason,
                        ["previousReason"] = schedule.PauseReason,
                    }, ct);
                }
            }
            else if (step.Action == PauseAction.Resume)
            {
                // The next occurrence after now: what was missed while Paused never runs (§3.5, AC-E11-22).
                var next = Recurrence.Next(schedule.Rrule, schedule.Tz, now, 1);
                var nextRunAt = next.Count > 0 ? next[0] : (DateTimeOffset?)null;
                if (await store.ResumeAsync(schedule, nextRunAt, now, ct))
                {
                    changed++;
                    await events.AuditAsync("schedule.resumed", schedule.TenantId, "system", schedule.RunId, new()
                    {
                        ["scheduleId"] = schedule.Id,
                        ["previousReason"] = schedule.PauseReason,
                        ["nextRunAt"] = nextRunAt,
                    }, ct);
                }
            }
        }

        if (changed > 0)
        {
            LogChanged(changed);
        }

        return changed;
    }

    /// <summary>
    /// The template the reports of a WhatsApp schedule are sent with (BR-DLV-E10-21): by tier, the link mode of the tenant
    /// and the language. The "no data" notice and the document fallback of a link with personal data are not counted: a
    /// pause of those templates does not pause the schedule.
    /// </summary>
    private static (string Name, string Language) TemplateOf(PauseCandidate schedule, TenantEntry tenant)
    {
        var choice = Templates.Select(schedule.Tier, tenant.Settings.Delivery.WhatsAppMode == "link", noData: false, DeliveryService.LanguageOf(schedule.Language));
        return (choice.Name, choice.Language);
    }

    [LoggerMessage(EventId = 11105, EventName = "schedules.pause_sync_changed", Level = LogLevel.Information, Message = "The pause sync paused or resumed {count} schedules")]
    private partial void LogChanged(int count);

    [LoggerMessage(EventId = 11106, EventName = "schedules.pause_event_failed", Level = LogLevel.Warning, Message = "The schedules of tenant {tenantId} could not be paused or resumed at once: {error}")]
    private partial void LogEventFailed(Guid tenantId, string error);
}
