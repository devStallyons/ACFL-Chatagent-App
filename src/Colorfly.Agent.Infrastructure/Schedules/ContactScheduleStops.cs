using Colorfly.Agent.Core.Delivery;
using Colorfly.Agent.Core.Schedules;
using Colorfly.Agent.Infrastructure.Delivery;

namespace Colorfly.Agent.Infrastructure.Schedules;

/// <summary>
/// What a contact change does to schedules in a process without the schedule service (the admin CLI): an opt-out stops
/// every WhatsApp schedule of the contact, with the same rows and events as <see cref="ScheduleService.StopWhatsAppAsync"/>
/// in the service, so the CLI and the admin API leave the same state (E14 §3.8 step 5, IR-009).
/// </summary>
internal sealed class ContactScheduleStops(ScheduleStore store, DeliveryEvents events, TimeProvider time) : IScheduleUnsubscriber
{
    /// <summary>Links of emails are opened on the public listener only.</summary>
    public Task<bool> UnsubscribeEmailAsync(Guid tenantId, Guid scheduleId, Guid contactId, CancellationToken ct) => Task.FromResult(false);

    public async Task<int> StopWhatsAppAsync(Guid tenantId, Guid contactId, CancellationToken ct)
    {
        var stopped = await store.StopForContactAsync(tenantId, null, contactId, Channels.WhatsApp, StopReasons.OptedOut, time.GetUtcNow(), ct);
        foreach (var id in stopped)
        {
            await events.AuditAsync("schedule.stopped", tenantId, "whatsapp", null, new() { ["scheduleId"] = id, ["stopReason"] = StopReasons.OptedOut }, ct);
        }

        return stopped.Count;
    }
}
