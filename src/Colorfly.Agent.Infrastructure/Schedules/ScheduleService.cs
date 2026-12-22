using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Colorfly.Agent.Catalogue;
using Colorfly.Agent.Catalogue.Specs;
using Colorfly.Agent.Core.Answers;
using Colorfly.Agent.Core.Conversations;
using Colorfly.Agent.Core.Delivery;
using Colorfly.Agent.Core.Exports;
using Colorfly.Agent.Core.Language;
using Colorfly.Agent.Core.Results;
using Colorfly.Agent.Core.Runs;
using Colorfly.Agent.Core.Runs.Events;
using Colorfly.Agent.Core.Schedules;
using Colorfly.Agent.Core.Tenancy;
using Colorfly.Agent.Core.Text;
using Colorfly.Agent.Core.Tools;
using Colorfly.Agent.Infrastructure.Delivery;
using Colorfly.Agent.Infrastructure.Exports;
using Colorfly.Agent.Infrastructure.Runs;
using Microsoft.Extensions.Options;

namespace Colorfly.Agent.Infrastructure.Schedules;

/// <summary>The clock of schedules. Tests move it without moving the clock of the whole service.</summary>
internal sealed class ScheduleClock(TimeProvider system) : TimeProvider
{
    public TimeSpan Offset { get; set; }

    public override DateTimeOffset GetUtcNow() => system.GetUtcNow() + Offset;
}

/// <summary>Proposals, decisions, lists and stops of schedules (UC-SCH-01, -02a, -02b), and the unsubscribe of E10.</summary>
internal sealed class ScheduleService(
    ScheduleStore store,
    DeliveryStore deliveries,
    DeliveryEvents events,
    ICatalogue catalogue,
    IResultStore results,
    ITenantRegistry registry,
    IEnumerable<IFileRenderer> renderers,
    ScheduleClock clock,
    SchedulePauseSync pauses,
    IOptions<ScheduleOptions> options,
    IOptions<DeliveryOptions> deliveryOptions,
    IOptions<ExportOptions> exportOptions) : IScheduler, IScheduleUnsubscriber
{
    internal static readonly JsonSerializerOptions Json = DeliveryService.Json;

    private static readonly TimeSpan India = TimeSpan.FromMinutes(330);

    private readonly HashSet<FileFormat> formats =
        [.. renderers.Select(renderer => renderer.Format).Where(exportOptions.Value.IsEnabled)];

    public async Task<ConfirmationPart> ProposeAsync(ToolCall toolCall, ScheduleProposal proposal, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(toolCall);
        ArgumentNullException.ThrowIfNull(proposal);
        var caller = toolCall.Run.Caller;
        var settings = options.Value;
        var now = clock.GetUtcNow();
        if (!settings.Enabled || !Channels.IsKnown(proposal.Channel) || !caller.Tenant.Settings.Delivery.Channels.Contains(proposal.Channel))
        {
            throw new ScheduleException(ScheduleErrors.ChannelDisabled, $"Reports by {proposal.Channel} are not available for this company. Say so.");
        }

        if (Recurrence.Validate(proposal.Recurrence, settings.Minutes) is { } wrong)
        {
            throw new ScheduleException(
                wrong,
                wrong == ScheduleErrors.FrequencyTooHigh
                    ? "A report can be sent at most once a day. Offer daily, weekly or monthly."
                    : $"This recurrence is not possible. Daily, weekly (days MO-SU) or monthly (day 1-31, -1 for the last day, or 1MO-4MO, -1FR) at a full hour or minute {string.Join(", ", settings.Minutes)}.")
            {
                Retryable = true,
                Path = "/recurrence",
            };
        }

        var (spec, title) = await SpecOfAsync(toolCall, proposal, ct);
        var contact = await deliveries.FindSelfAsync(caller.TenantId, caller.UserId, proposal.Channel, ct);
        if (contact is not { IsUsable: true })
        {
            throw new ScheduleException(
                ScheduleErrors.NoVerifiedContact,
                $"The user has no verified {(proposal.Channel == Channels.Email ? "email address" : "WhatsApp number")}. Tell them: Ask your administrator to add and verify it.");
        }

        if (proposal.Channel == Channels.WhatsApp && !contact.IsOptedIn)
        {
            throw new ScheduleException(ScheduleErrors.NotOptedIn, "The user has not agreed to get reports on WhatsApp, or has stopped them. Offer email instead.");
        }

        var format = FormatOf(proposal, caller);
        var rrule = Recurrence.ToRrule(proposal.Recurrence, caller.Tenant.Settings.Schedule.MorningTime, settings.Evening);
        var next = Recurrence.Next(rrule, Recurrence.India, now, 3);
        var language = ReplyLanguages.TagOf(toolCall.Language);
        var interpretation = InterpretationOf(spec);
        var id = Guid.NewGuid();
        var confirmationId = "cf_" + Crockford32.Random(26);
        var expires = now.AddMinutes(deliveryOptions.Value.ConfirmationTtlMinutes);
        var draft = new ScheduleRow(
            id, caller.TenantId, caller.UserId, caller.Role, toolCall.Run.ThreadId, toolCall.Run.RunId.Value, SafeText.Cut(title, 200), interpretation,
            JsonSerializer.Serialize(spec with { ResultHandle = null }, QuerySpecJson.Options), spec.Tier, rrule, Recurrence.India, DtstartOf(next[0]),
            proposal.Channel, ExportFileName.ExtensionOf(format), language, contact.Id, contact.Masked, ScheduleStatuses.Draft, null, null, confirmationId, null, null, 0, now);
        var card = new ConfirmationRow(
            confirmationId, caller.TenantId, caller.UserId, caller.Role, toolCall.Run.RunId.Value, toolCall.Run.ThreadId, "schedule",
            new JsonObject { ["scheduleId"] = id }.ToJsonString(), "Pending", null, now, expires);
        if (await store.InsertDraftAsync(draft, card, settings.MaxActivePerUser, settings.MaxActivePerTenant, now, ct) is not { } superseded)
        {
            throw new ScheduleException(
                ScheduleErrors.LimitReached,
                $"The user has reached the limit of {settings.MaxActivePerUser} scheduled reports. Tell them to stop one first.");
        }

        foreach (var old in superseded)
        {
            await events.AuditAsync("schedule.stopped", caller.TenantId, caller.UserId, toolCall.Run.RunId.Value, new() { ["scheduleId"] = old, ["stopReason"] = StopReasons.Superseded }, ct);
        }

        var humanText = Recurrence.Describe(rrule);
        await events.AuditAsync("schedule.proposed", caller.TenantId, caller.UserId, toolCall.Run.RunId.Value, new()
        {
            ["scheduleId"] = id,
            ["confirmationId"] = confirmationId,
            ["rrule"] = rrule,
            ["channel"] = proposal.Channel,
            ["contactId"] = ContactRefs.Of(contact.Id),
            ["recipientMasked"] = contact.Masked,
            ["format"] = draft.Format,
            ["tier"] = spec.Tier,
        }, ct);
        var warnings = new List<string>();
        if (Recurrence.WarningOf(rrule) is { } skips)
        {
            warnings.Add(skips);
        }

        if (spec.TimeRange is { Preset: TimePreset.Custom })
        {
            warnings.Add("Fixed period: every run shows the same days");
        }

        var summary = SafeText.Cut($"{draft.Title}, {humanText}, {draft.Format} by {(proposal.Channel == Channels.Email ? "email" : "WhatsApp")} to {contact.Masked}", 200);
        return new ConfirmationPart(
            confirmationId,
            "schedule",
            summary,
            new(proposal.Channel, contact.Masked, format, null, null, null, spec.Tier == 3)
            {
                ScheduleId = id,
                Schedule = new(draft.Title, interpretation, rrule, Recurrence.India, humanText, next[0], [.. next.Select(UtcText)]) { Warnings = warnings },
            },
            expires);
    }

    public async Task<ConfirmationPart> ProposeStopAsync(ToolCall toolCall, IReadOnlyList<Guid> scheduleIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(toolCall);
        ArgumentNullException.ThrowIfNull(scheduleIds);
        var caller = toolCall.Run.Caller;
        var found = new List<ScheduleRow>();
        foreach (var id in scheduleIds.Distinct())
        {
            var schedule = await store.GetOwnAsync(caller.TenantId, caller.UserId, id, ct)
                ?? throw new ScheduleException(ScheduleErrors.NotFound, "There is no such schedule. Use an id from list_schedules.") { Retryable = true, Path = "/scheduleIds" };
            if (schedule.Status is not (ScheduleStatuses.Active or ScheduleStatuses.Paused or ScheduleStatuses.Failed))
            {
                throw new ScheduleException(ScheduleErrors.AlreadyStopped, "That schedule is already stopped. Say so.") { Path = "/scheduleIds" };
            }

            found.Add(schedule);
        }

        var now = clock.GetUtcNow();
        var confirmationId = "cf_" + Crockford32.Random(26);
        var expires = now.AddMinutes(deliveryOptions.Value.ConfirmationTtlMinutes);
        await deliveries.InsertConfirmationAsync(
            new(confirmationId, caller.TenantId, caller.UserId, caller.Role, toolCall.Run.RunId.Value, toolCall.Run.ThreadId, "stopSchedule",
                new JsonObject { ["scheduleIds"] = new JsonArray([.. found.Select(schedule => JsonValue.Create(schedule.Id))]) }.ToJsonString(), "Pending", null, now, expires),
            ct);
        var first = found[0];
        var summary = found.Count == 1
            ? $"Stop '{first.Title}', {first.Format} by {NameOf(first.Channel)}, {Recurrence.Describe(first.Rrule)}?"
            : $"Stop {found.Count} scheduled reports: {string.Join(", ", found.Select(schedule => $"'{schedule.Title}'"))}?";
        return new ConfirmationPart(
            confirmationId,
            "stopSchedule",
            SafeText.Cut(summary, 200),
            new(first.Channel, first.RecipientMasked, FormatOf(first.Format), null, null, null, first.Tier == 3)
            {
                ScheduleId = first.Id,
                ScheduleIds = [.. found.Select(schedule => schedule.Id)],
                Schedule = found.Count == 1 ? CardOf(first, now) : null,
            },
            expires);
    }

    public async Task<ScheduleDecision?> DecideAsync(TenantUserContext caller, string confirmationId, bool approve, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(caller);
        if (confirmationId is not { Length: 29 } || !confirmationId.StartsWith("cf_", StringComparison.Ordinal)
            || await deliveries.GetConfirmationAsync(caller.TenantId, caller.UserId, confirmationId, ct) is not { Kind: "schedule" or "stopSchedule" } confirmation)
        {
            return null; // E10 answers: its own kind, or 404
        }

        var now = clock.GetUtcNow();
        var payload = JsonNode.Parse(confirmation.PayloadJson)!.AsObject();
        IReadOnlyList<Guid> ids = confirmation.Kind == "schedule"
            ? [payload["scheduleId"]!.GetValue<Guid>()]
            : [.. payload["scheduleIds"]!.AsArray().Select(id => id!.GetValue<Guid>())];
        if (confirmation.Status == "Pending" && confirmation.ExpiresAt <= now)
        {
            await deliveries.CloseConfirmationAsync(confirmation.TenantId, confirmation.Id, "Expired", now, ct);
            await ExpireDraftsAsync(AgentDbScope.Tenant(caller.TenantId), ct);
            confirmation = confirmation with { Status = "Expired" };
        }

        switch (confirmation.Status, approve)
        {
            case ("Expired", _):
                throw new ConfirmationException("This request has expired. Ask again.");
            case ("Rejected", false) or ("Approved", true):
                return await StateAsync(caller, confirmation.Id, ids[0], null, ct);
            case ("Rejected", true) or ("Approved", false) or ("Failed", _):
                throw new ConfirmationException("This request was already decided.");
            case ("Pending", false):
                if (!await deliveries.CloseConfirmationAsync(confirmation.TenantId, confirmation.Id, "Rejected", now, ct))
                {
                    return await DecideAsync(caller, confirmationId, approve, ct); // decided at the same moment
                }

                if (confirmation.Kind == "schedule")
                {
                    await store.StopAsync(caller.TenantId, caller.UserId, ids, StopReasons.Rejected, now, ct, drafts: true);
                    await events.AuditAsync("schedule.rejected", caller.TenantId, caller.UserId, confirmation.RunId, new() { ["scheduleId"] = ids[0], ["confirmationId"] = confirmation.Id }, ct);
                }

                return await StateAsync(caller, confirmation.Id, ids[0], null, ct);
        }

        if (confirmation.Kind == "stopSchedule")
        {
            if (!await store.ApproveStopAsync(confirmation.Id, caller.TenantId, caller.UserId, ids, now, ct))
            {
                return await DecideAsync(caller, confirmationId, approve, ct);
            }

            foreach (var id in ids)
            {
                await events.AuditAsync("schedule.stopped", caller.TenantId, caller.UserId, confirmation.RunId, new() { ["scheduleId"] = id, ["stopReason"] = StopReasons.UserChat }, ct);
            }

            return await StateAsync(caller, confirmation.Id, ids[0], null, ct);
        }

        // FR-SCH-002: everything is checked again; a failure keeps the Draft until its card expires (10a).
        var schedule = await store.GetOwnAsync(caller.TenantId, caller.UserId, ids[0], ct) ?? throw new NotFoundException(RefTypes.Confirmation);
        if (await RecheckAsync(schedule, ct) is { Reason: { } reason })
        {
            return new(confirmation.Id, ScheduleStatuses.Draft, schedule.Id, null, reason, MessageOf(reason));
        }

        var settings = options.Value;
        var (user, tenant) = await store.CountActiveAsync(caller.TenantId, caller.UserId, schedule.Id, ct);
        if (user >= settings.MaxActivePerUser || tenant >= settings.MaxActivePerTenant)
        {
            return new(confirmation.Id, ScheduleStatuses.Draft, schedule.Id, null, ScheduleErrors.LimitReached, MessageOf(ScheduleErrors.LimitReached));
        }

        var next = Recurrence.Next(schedule.Rrule, schedule.Tz, now, 1)[0];
        if (!await store.ActivateAsync(confirmation.TenantId, confirmation.Id, schedule.Id, next, new JsonObject { ["scheduleId"] = schedule.Id }.ToJsonString(), now, ct))
        {
            return await DecideAsync(caller, confirmationId, approve, ct); // another request was faster, or the card just expired
        }

        await events.AuditAsync("schedule.activated", caller.TenantId, caller.UserId, confirmation.RunId, new()
        {
            ["scheduleId"] = schedule.Id,
            ["confirmationId"] = confirmation.Id,
            ["nextRunAt"] = next,
        }, ct);
        return await StateAsync(caller, confirmation.Id, schedule.Id, null, ct);
    }

    public async Task<IReadOnlyList<ScheduleView>> ListAsync(TenantUserContext caller, bool includeStopped, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(caller);
        IReadOnlyList<string> statuses = includeStopped
            ? [ScheduleStatuses.Active, ScheduleStatuses.Paused, ScheduleStatuses.Failed, ScheduleStatuses.Stopped]
            : [ScheduleStatuses.Active, ScheduleStatuses.Paused, ScheduleStatuses.Failed];
        var views = new List<ScheduleView>();
        foreach (var schedule in await store.ListOwnAsync(caller.TenantId, caller.UserId, statuses, ct))
        {
            var lastRuns = await store.LastRunsAsync(schedule.TenantId, schedule.Id, 1, ct);
            var last = lastRuns.Count > 0 ? lastRuns[0] : null;
            views.Add(ViewOf(schedule, last));
        }

        return views;
    }

    public async Task<ScheduleDetail?> GetAsync(TenantUserContext caller, Guid scheduleId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(caller);
        if (await store.GetOwnAsync(caller.TenantId, caller.UserId, scheduleId, ct) is not { } schedule)
        {
            return null;
        }

        var runs = await store.LastRunsAsync(schedule.TenantId, schedule.Id, 10, ct);
        return new(
            ViewOf(schedule, runs.Count > 0 ? runs[0] : null),
            [.. runs.Select(run => new ScheduleRunView(run.PlannedAt, run.StartedAt, run.Outcome, run.ReasonCode, run.RowCount, DeliveryStatusOf(run.DeliveryStatus)))]);
    }

    public async Task<bool> StopAsync(TenantUserContext caller, Guid scheduleId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(caller);
        if (await store.GetOwnAsync(caller.TenantId, caller.UserId, scheduleId, ct) is not { Status: not ScheduleStatuses.Draft })
        {
            return false;
        }

        foreach (var id in await store.StopAsync(caller.TenantId, caller.UserId, [scheduleId], StopReasons.UserRest, clock.GetUtcNow(), ct))
        {
            await events.AuditAsync("schedule.stopped", caller.TenantId, caller.UserId, null, new() { ["scheduleId"] = id, ["stopReason"] = StopReasons.UserRest }, ct);
        }

        return true; // also when it was stopped before
    }

    public async Task<bool> UnsubscribeEmailAsync(Guid tenantId, Guid scheduleId, Guid contactId, CancellationToken ct)
    {
        var stopped = await store.StopForContactAsync(tenantId, scheduleId, contactId, Channels.Email, StopReasons.Unsubscribed, clock.GetUtcNow(), ct);
        foreach (var id in stopped)
        {
            await events.AuditAsync("schedule.stopped", tenantId, "list_unsubscribe", null, new() { ["scheduleId"] = id, ["stopReason"] = StopReasons.Unsubscribed }, ct);
        }

        return stopped.Count > 0;
    }

    public async Task<int> StopWhatsAppAsync(Guid tenantId, Guid contactId, CancellationToken ct)
    {
        var stopped = await store.StopForContactAsync(tenantId, null, contactId, Channels.WhatsApp, StopReasons.OptedOut, clock.GetUtcNow(), ct);
        foreach (var id in stopped)
        {
            await events.AuditAsync("schedule.stopped", tenantId, "whatsapp", null, new() { ["scheduleId"] = id, ["stopReason"] = StopReasons.OptedOut }, ct);
        }

        return stopped.Count;
    }

    public Task<int> PauseForAsync(PauseCause cause, Guid tenantId, string? userId, CancellationToken ct) => pauses.PauseForAsync(cause, tenantId, userId, ct);

    public Task<int> ResumeForAsync(PauseCause cause, Guid tenantId, string? userId, CancellationToken ct) => pauses.ResumeForAsync(cause, tenantId, userId, ct);

    /// <summary>The expiry sweep (§8.2): Drafts whose card has expired are Stopped.</summary>
    /// <param name="scope">One tenant on a request, or every tenant for the dispatcher job.</param>
    /// <param name="ct">Cancels the call.</param>
    internal async Task ExpireDraftsAsync(AgentDbScope scope, CancellationToken ct)
    {
        foreach (var (id, tenantId, userId) in await store.ExpireDraftsAsync(scope, clock.GetUtcNow(), ct))
        {
            await events.AuditAsync("schedule.expired", tenantId, userId, null, new() { ["scheduleId"] = id }, ct);
        }
    }

    /// <summary>
    /// The checks of FR-SCH-002 and FR-SCH-006 in the order of BR-SCH-E11-11. Gives the first failing reason, or the role and
    /// the tenant the run goes on with.
    /// </summary>
    internal async Task<Recheck> RecheckAsync(ScheduleRow schedule, CancellationToken ct)
    {
        if (!registry.TryGetById(schedule.TenantId, out var tenant) || tenant.Status != TenantStatus.Enabled)
        {
            return new(ScheduleReasons.TenantDisabled, null, null);
        }

        // The last role comes only from runs whose scope resolved (DR-0238).
        var user = await store.TenantUserAsync(schedule.TenantId, schedule.UserId, ct);
        if (user is { Status: not "Active" })
        {
            return new(ScheduleReasons.UserInactive, null, tenant);
        }

        var role = user?.LastRole ?? schedule.Role;
        var spec = JsonSerializer.Deserialize<QuerySpec>(schedule.SpecJson, QuerySpecJson.Options)!;
        if (SpecProblem(spec, role, tenant) is { } problem)
        {
            return new(problem, role, tenant);
        }

        var contact = await deliveries.GetContactAsync(AgentDbScope.Tenant(schedule.TenantId), schedule.RecipientRef, ct);
        if (contact is not { IsUsable: true } || contact.TenantId != schedule.TenantId || contact.UserId != schedule.UserId || contact.Channel != schedule.Channel)
        {
            return new(ScheduleReasons.ContactUnverified, role, tenant);
        }

        return schedule.Channel == Channels.WhatsApp && !contact.IsOptedIn ? new(ScheduleReasons.NotOptedIn, role, tenant) : new(null, role, tenant);
    }

    /// <summary>A <c>colorfly.notice</c> behind the answer of the run that proposed the schedule (BR-SCH-E11-19).</summary>
    internal Task NoticeAsync(ScheduleRow schedule, NoticeCode code, string text, CancellationToken ct)
    {
        if (schedule.RunId is null)
        {
            return Task.CompletedTask;
        }

        var part = new NoticePart(NoticeLevel.Warning, code, SafeText.Cut(text, 300));
        return deliveries.AppendPartAsync(schedule.TenantId, schedule.RunId, part.EventName, part.Text, JsonSerializer.Serialize(part, Json), ct);
    }

    internal static string UtcText(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    internal static string IndiaText(DateTimeOffset at) => at.ToOffset(India).ToString("ddd dd MMM yyyy, HH:mm 'IST'", CultureInfo.InvariantCulture);

    internal static FileFormat FormatOf(string extension) => extension switch
    {
        "csv" => FileFormat.Csv,
        "docx" => FileFormat.Docx,
        "pdf" => FileFormat.Pdf,
        _ => FileFormat.Xlsx,
    };

    internal static string NameOf(string channel) => channel == Channels.Email ? "email" : "WhatsApp";

    /// <summary>Tier 3 needs it on for tenant and role; reports and metrics must be in the catalogue of the role.</summary>
    private string? SpecProblem(QuerySpec spec, string role, TenantEntry tenant)
    {
        if (spec.Kind == SpecKind.Sql)
        {
            return tenant.Settings.Tier3.Enabled && tenant.Settings.Tier3.Roles.Contains(role, StringComparer.Ordinal) ? null : ScheduleReasons.Tier3Disabled;
        }

        if (Checks(role))
        {
            return null;
        }

        return Checks("ADMIN") ? ScheduleReasons.ReportNotAllowed : ScheduleReasons.SpecInvalid;

        bool Checks(string asRole)
        {
            try
            {
                new SpecChecker(new CatalogueView(catalogue.Current, asRole)).Check(spec with { ResultHandle = null });
                return true;
            }
            catch (SpecException)
            {
                return false;
            }
        }
    }

    /// <summary>The query to schedule: the newest result of the thread, else the last query, or a report of the catalogue.</summary>
    private async Task<(QuerySpec Spec, string Title)> SpecOfAsync(ToolCall toolCall, ScheduleProposal proposal, CancellationToken ct)
    {
        var caller = toolCall.Run.Caller;
        var view = new CatalogueView(catalogue.Current, caller.Role);
        QuerySpec? spec;
        string? title = null;
        if (proposal.SpecSource == "report")
        {
            var report = view.Report(proposal.ReportId ?? "");
            var preset = report?.DefaultTimeRange ?? TimePreset.MonthToDate;
            spec = new QuerySpec
            {
                Kind = SpecKind.Report,
                ReportId = proposal.ReportId,
                Params = proposal.Parameters,
                CatalogueVersion = view.Snapshot.Version,
                TimeRange = new(preset, null, toolCall.Today, toolCall.Today),
            };
            title = report?.Title.In(toolCall.Language);
        }
        else if (await deliveries.FindResultAsync(caller.TenantId, caller.UserId, toolCall.Run.ThreadId, null, clock.GetUtcNow(), ct) is { } found
            && await results.GetAnswerAsync(caller, found.Handle, ct) is { } answer)
        {
            spec = answer.Spec;
            title = answer.Labels.Title;
        }
        else
        {
            spec = toolCall.LastQuery?.Spec;
        }

        if (spec is null)
        {
            throw new ScheduleException(ScheduleErrors.SpecNotSchedulable, "There is no query to schedule. Query the data first, or name a report.") { Retryable = true, Path = "/specSource" };
        }

        if (registry.TryGetById(caller.TenantId, out var tenant) && SpecProblem(spec, caller.Role, tenant) is { } problem)
        {
            throw new ScheduleException(
                ScheduleErrors.SpecNotSchedulable,
                problem == ScheduleReasons.Tier3Disabled ? "Queries written as SQL cannot be scheduled for this user. Say so." : "This report cannot be scheduled. Use one from the catalogue search.")
            {
                Path = "/specSource",
            };
        }

        title ??= spec.Kind switch
        {
            SpecKind.Report => view.Report(spec.ReportId!)?.Title.In(toolCall.Language),
            SpecKind.Metric => string.Join(" and ", spec.Metrics.Select(id => view.Metric(id)?.Title.In(toolCall.Language) ?? id)),
            _ => spec.Purpose,
        };
        return (spec, title ?? "Report");
    }

    private FileFormat FormatOf(ScheduleProposal proposal, TenantUserContext caller)
    {
        // WhatsApp: pdf by default and no CSV document; email: xlsx by default (BR-SCH-E11-07, BR-DLV-E10-22).
        var format = proposal.Format ?? (proposal.Channel == Channels.WhatsApp && formats.Contains(FileFormat.Pdf) ? FileFormat.Pdf : FileFormat.Xlsx);
        if (proposal.Channel == Channels.WhatsApp && format == FileFormat.Csv)
        {
            format = FileFormat.Xlsx;
        }

        var allowed = caller.Tenant.Settings.ExportFormats;
        var offered = formats.Where(known => allowed is null || allowed.Contains(ExportFileName.ExtensionOf(known), StringComparer.OrdinalIgnoreCase)).ToList();
        return offered.Contains(format)
            ? format
            : throw new ScheduleException(ScheduleErrors.FormatUnavailable, $"This format is not available. Offer {string.Join(" or ", offered.Select(ExportFileName.ExtensionOf))}.")
            {
                Retryable = offered.Count > 0,
                Path = "/format",
            };
    }

    private static string? InterpretationOf(QuerySpec spec) => spec.TimeRange switch
    {
        null => null,
        { Preset: TimePreset.Custom } range => $"Fixed period {IndianFormatter.Date(range.From)} to {IndianFormatter.Date(range.To)}",
        { Preset: TimePreset.LastNDays, N: { } n } => string.Create(CultureInfo.InvariantCulture, $"Period: last {n} days, worked out at each run"),
        { } range => $"Period: {JsonSerializer.Serialize(range.Preset, QuerySpecJson.Options).Trim('"').Replace('_', ' ')}, worked out at each run",
    };

    private static DateTime DtstartOf(DateTimeOffset first) => first.ToOffset(India).DateTime;

    private static ScheduleCard CardOf(ScheduleRow schedule, DateTimeOffset now)
    {
        var next = schedule.Status == ScheduleStatuses.Active ? Recurrence.Next(schedule.Rrule, schedule.Tz, now, 3) : [];
        return new(schedule.Title, schedule.Interpretation, schedule.Rrule, schedule.Tz, Recurrence.Describe(schedule.Rrule), schedule.NextRunAt ?? now, [.. next.Select(UtcText)]);
    }

    private async Task<ScheduleDecision> StateAsync(TenantUserContext caller, string confirmationId, Guid scheduleId, string? reason, CancellationToken ct)
    {
        var schedule = await store.GetOwnAsync(caller.TenantId, caller.UserId, scheduleId, ct);
        var status = schedule?.Status ?? ScheduleStatuses.Stopped;
        var message = status switch
        {
            ScheduleStatuses.Active => $"Scheduled. Next run {IndiaText(schedule!.NextRunAt!.Value)}.",
            ScheduleStatuses.Stopped when schedule?.StopReason == StopReasons.Rejected => "Not scheduled.",
            ScheduleStatuses.Stopped => "Stopped. No further runs.",
            _ => "Nothing was changed.",
        };
        return new(confirmationId, status, scheduleId, status == ScheduleStatuses.Active ? schedule!.NextRunAt : null, reason, message);
    }

    private static string MessageOf(string reason) => reason switch
    {
        ScheduleReasons.TenantDisabled => "Reports are switched off for your company at the moment.",
        ScheduleReasons.UserInactive => "Your access is blocked. Contact your administrator.",
        ScheduleReasons.ReportNotAllowed or ScheduleReasons.SpecInvalid => "This report is not available to you any more.",
        ScheduleReasons.Tier3Disabled => "Queries written as SQL cannot be scheduled for you.",
        ScheduleReasons.ContactUnverified => "Your contact is not verified. Ask your administrator to verify it.",
        ScheduleReasons.NotOptedIn => "You have not agreed to get reports on WhatsApp, or have stopped them.",
        ScheduleErrors.LimitReached => "You have reached the limit of scheduled reports. Stop one first.",
        _ => "The report could not be scheduled.",
    };

    private static ScheduleView ViewOf(ScheduleRow schedule, ScheduleRunRow? last) => new(
        schedule.Id, schedule.Title, schedule.Interpretation, schedule.Tier, Recurrence.Describe(schedule.Rrule), schedule.Rrule, schedule.Tz,
        schedule.Status == ScheduleStatuses.Active ? schedule.NextRunAt : null, schedule.Format, schedule.Channel, schedule.RecipientMasked, schedule.Status,
        schedule.PauseReason, schedule.StopReason, schedule.CreatedAt,
        last is null ? null : new(last.PlannedAt, last.Outcome, DeliveryStatusOf(last.DeliveryStatus)));

    private static string? DeliveryStatusOf(string? status) =>
        status is null ? null : Enum.TryParse<DeliveryStatus>(status, out var parsed) ? DeliveryStatuses.ExternalOf(parsed) : status;
}

/// <summary>The outcome of the re-check: the first failing reason, else null, with the role and tenant to go on with.</summary>
internal sealed record Recheck(string? Reason, string? Role, TenantEntry? Tenant);
