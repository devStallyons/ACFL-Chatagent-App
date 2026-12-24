using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Colorfly.Agent.Core.Answers;
using Colorfly.Agent.Core.Audit;
using Colorfly.Agent.Core.Conversations;
using Colorfly.Agent.Core.Delivery;
using Colorfly.Agent.Core.Exports;
using Colorfly.Agent.Core.Language;
using Colorfly.Agent.Core.Results;
using Colorfly.Agent.Core.Runs;
using Colorfly.Agent.Core.Runs.Events;
using Colorfly.Agent.Core.Tenancy;
using Colorfly.Agent.Core.Text;
using Colorfly.Agent.Core.Tools;
using Colorfly.Agent.Infrastructure.Runs;
using Microsoft.Extensions.Options;

namespace Colorfly.Agent.Infrastructure.Delivery;

/// <summary>The clock of deliveries. Tests move it without moving the clock of the whole service.</summary>
internal sealed class DeliveryClock(TimeProvider system) : TimeProvider
{
    public TimeSpan Offset { get; set; }

    public override DateTimeOffset GetUtcNow() => system.GetUtcNow() + Offset;
}

/// <summary>What a confirmation of a delivery holds (E10 §3.1 step 7).</summary>
internal sealed record DeliveryPayload(
    string Channel, Guid ContactId, string FileId, string Format, string Mode, string? TemplateName, string? TemplateLanguage, string Language,
    string RecipientMasked, string FileName, long SizeBytes, bool Unverified, string Provider, DeliveryContent Content);

/// <summary>Proposals, decisions and scheduled deliveries (UC-DLV-00, -01 steps 1-4, -06).</summary>
internal sealed class DeliveryService(
    DeliveryStore store,
    DeliveryData data,
    Lazy<IExportService> exports,
    IResultStore results,
    ITenantRegistry registry,
    IEmailSender email,
    IDeliveryQueue queue,
    DeliveryEvents events,
    DeliveryClock clock,
    IOptions<DeliveryOptions> options,
    IOptions<EmailOptions> emailOptions,
    IOptions<WhatsAppOptions> whatsAppOptions,
    IEnumerable<IFileRenderer> renderers) : IDeliverer
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static readonly TimeSpan India = TimeSpan.FromMinutes(330);

    public async Task<DeliveryProposal> ProposeAsync(ToolCall toolCall, DeliveryRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(toolCall);
        ArgumentNullException.ThrowIfNull(request);
        var caller = toolCall.Run.Caller;
        var now = clock.GetUtcNow();
        var channel = request.Channel;
        if (!options.Value.Enabled || !Channels.IsKnown(channel) || !caller.Tenant.Settings.Delivery.Channels.Contains(channel))
        {
            throw new DeliveryException(DeliveryErrors.ChannelUnavailable, $"Sending by {channel} is not available for this company. Say so.");
        }

        // MVP: only the caller's own contact. Contact ids are refused even when they are the caller's own (BR-DLV-E10-02).
        if (request.Recipient != "self")
        {
            throw new DeliveryException(DeliveryErrors.RecipientNotAllowed, "Files can only be sent to the user's own contact. Use recipient self.") { Retryable = true };
        }

        var contact = await store.FindSelfAsync(caller.TenantId, caller.UserId, channel, ct);
        if (contact is not { IsUsable: true })
        {
            throw new DeliveryException(
                DeliveryErrors.ContactNotVerified,
                $"The user has no verified {(channel == Channels.Email ? "email address" : "WhatsApp number")}. Tell them: Ask your administrator to add and verify your {(channel == Channels.Email ? "email" : "WhatsApp number")}.");
        }

        if (channel == Channels.WhatsApp && !contact.IsOptedIn)
        {
            throw new DeliveryException(DeliveryErrors.NotOptedIn, "The user has not agreed to get reports on WhatsApp, or has stopped them. Offer email instead.");
        }

        await CheckLimitAsync(caller.TenantId, caller.UserId, now, ct);

        // pdf by default on WhatsApp where the tenant has it, xlsx on email (BR-DLV-E10-22, E10 §5 propose_delivery).
        var pdf = renderers.Any(renderer => renderer.Format == FileFormat.Pdf)
            && (caller.Tenant.Settings.ExportFormats is not { } allowed || allowed.Contains("pdf", StringComparer.OrdinalIgnoreCase));
        var format = request.Format ?? (channel == Channels.WhatsApp && pdf ? FileFormat.Pdf : FileFormat.Xlsx);
        var linkMode = channel == Channels.WhatsApp && caller.Tenant.Settings.Delivery.WhatsAppMode == "link";
        if (channel == Channels.WhatsApp && format == FileFormat.Csv && !linkMode)
        {
            format = FileFormat.Xlsx; // WhatsApp has no CSV document (BR-DLV-E10-22)
        }

        var handle = request.ResultRef == "last" ? null : request.ResultRef;
        var result = await store.FindResultAsync(caller.TenantId, caller.UserId, toolCall.Run.ThreadId, handle, now, ct)
            ?? throw new ExportException(ExportErrors.ResultNotFound, "There is no stored result to send. Query the data first.") { Retryable = true };

        // A file for WhatsApp has its personal data masked unless the tenant has opted in (DR-0131); then the role decides.
        var forceMask = channel == Channels.WhatsApp && !caller.Tenant.Settings.Delivery.WhatsAppAllowPii;
        var file = await exports.Value.CreateAsync(toolCall, result.Handle, format, includeChart: true, forceMask, ct);
        var row = await store.GetFileAsync(AgentDbScope.Tenant(caller.TenantId), file.Part.FileId, ct) ?? throw new InvalidOperationException("The new file has no row.");
        string mode;
        if (channel == Channels.Email)
        {
            mode = EmailRules.ModeOf(row.Size, row.ContainsPii, emailOptions.Value.AttachMaxBytes)
                ?? throw new DeliveryException(DeliveryErrors.TooLargeForEmail, "The file has personal data and is too large for email. Tell the user: Download it in the app instead.");
        }
        else
        {
            mode = linkMode && !row.ContainsPii ? "template_link" : "document";
            if (mode == "document" && format == FileFormat.Csv)
            {
                throw new DeliveryException(DeliveryErrors.ChannelUnavailable, "A CSV file with personal data cannot be sent on WhatsApp. Offer xlsx.") { Retryable = true };
            }
        }

        TemplateChoice? template = null;
        if (channel == Channels.WhatsApp)
        {
            template = Templates.Select(file.Tier, mode == "template_link", noData: false, toolCall.Language);
            if (!await IsTemplateUsableAsync(template, ct))
            {
                throw new DeliveryException(DeliveryErrors.ChannelUnavailable, "WhatsApp messages are paused at the moment. Offer email instead.");
            }
        }

        var answer = await results.GetAnswerAsync(caller, result.Handle, ct);
        var preview = channel == Channels.Email ? await exports.Value.PreviewAsync(toolCall, result.Handle, EmailRules.PreviewRows, EmailRules.PreviewColumns, ct) : null;
        var content = new DeliveryContent(
            file.Title,
            preview?.Interpretation,
            file.Tier,
            row.Rows,
            answer?.ShownPeriod is { } period ? PeriodText(period.From, period.To) : null,
            caller.Tenant.DisplayName,
            Narrative: await store.NarrativeOfAsync(caller.TenantId, result.RunId, ct) is { } narrative ? SafeText.Cut(narrative, 2_000) : null,
            preview);
        var payload = new DeliveryPayload(
            channel, contact.Id, row.Id, ExportFileName.ExtensionOf(format), mode, template?.Name, template?.Language, ReplyLanguages.TagOf(toolCall.Language),
            contact.Masked, row.Name, row.Size, file.Tier == 3, channel == Channels.Email ? email.Provider : "whatsapp", content);
        var id = "cf_" + Crockford32.Random(26);
        var expires = now.AddMinutes(options.Value.ConfirmationTtlMinutes);
        await store.InsertConfirmationAsync(
            new(id, caller.TenantId, caller.UserId, caller.Role, toolCall.Run.RunId.Value, toolCall.Run.ThreadId, "delivery", JsonSerializer.Serialize(payload, Json),
                "Pending", null, now, expires),
            ct);
        var summary = SafeText.Cut(
            data.Text(toolCall.Language, channel == Channels.Email ? "card_email" : "card_whatsapp", ("title", file.Title), ("format", payload.Format), ("recipient", contact.Masked)),
            200);
        var card = new ConfirmationPart(
            id, "delivery", summary, new(channel, contact.Masked, format, row.Name, row.Size, mode, file.Tier == 3), expires);
        await events.AuditAsync("delivery.proposed", caller.TenantId, caller.UserId, toolCall.Run.RunId.Value, new()
        {
            ["confirmationId"] = id,
            ["channel"] = channel,
            ["contactId"] = ContactRefs.Of(contact.Id),
            ["recipientMasked"] = contact.Masked,
            ["fileId"] = row.Id,
            ["mode"] = mode,
        }, ct);
        return new(card, row.Id);
    }

    public async Task<ConfirmationDecision> DecideAsync(TenantUserContext caller, string confirmationId, bool approve, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(caller);
        var language = LanguageOf(null);
        if (confirmationId is not { Length: 29 } || !confirmationId.StartsWith("cf_", StringComparison.Ordinal)
            || await store.GetConfirmationAsync(caller.TenantId, caller.UserId, confirmationId, ct) is not { } confirmation)
        {
            throw new NotFoundException(RefTypes.Confirmation);
        }

        var payload = confirmation.Kind == "delivery" ? JsonSerializer.Deserialize<DeliveryPayload>(confirmation.PayloadJson, Json)! : null;
        language = LanguageOf(payload?.Language);
        var now = clock.GetUtcNow();
        if (confirmation.Status == "Pending" && confirmation.ExpiresAt <= now)
        {
            await store.CloseConfirmationAsync(confirmation.TenantId, confirmation.Id, "Expired", now, ct);
            confirmation = confirmation with { Status = "Expired" };
        }

        switch (confirmation.Status, approve)
        {
            case ("Expired", _):
                throw new ConfirmationException(data.Text(language, "expired"));
            case ("Rejected", false):
                return new(confirmation.Id, "rejected", null, null, null, data.Text(language, "rejected"));
            case ("Approved", true):
                return await StoredAsync(confirmation, language, ct);
            case ("Rejected", true) or ("Approved", false) or ("Failed", _):
                throw new ConfirmationException("This request was already decided.");
            case ("Pending", false):
                if (!await store.CloseConfirmationAsync(confirmation.TenantId, confirmation.Id, "Rejected", now, ct))
                {
                    return await DecideAsync(caller, confirmationId, approve, ct); // decided at the same moment
                }

                await events.AuditAsync("delivery.rejected", caller.TenantId, caller.UserId, confirmation.RunId, new() { ["confirmationId"] = confirmation.Id }, ct);
                return new(confirmation.Id, "rejected", null, null, null, data.Text(language, "rejected"));
        }

        if (payload is null)
        {
            throw new ConfirmationException("This request cannot be approved here.");
        }

        var reason = await RecheckAsync(caller.TenantId, caller.UserId, payload, checkLimit: true, now, ct);
        var delivery = new NewDelivery(
            caller.TenantId, caller.UserId, confirmation.RunId, null, null, confirmation.Id, payload.Channel, payload.ContactId, payload.RecipientMasked,
            payload.FileId, payload.Mode, payload.TemplateName, payload.TemplateLanguage, payload.Language, JsonSerializer.Serialize(payload.Content, Json),
            reason is null ? DeliveryStatus.Queued : DeliveryStatus.Cancelled, reason, payload.Provider, "cf:" + confirmation.Id);
        var made = await store.ApproveAsync(confirmation.Id, delivery, "{}", now, ct);
        if (made is null)
        {
            return await DecideAsync(caller, confirmationId, approve, ct); // another request was faster, or it just expired
        }

        await events.AuditAsync(reason is null ? "delivery.approved" : "delivery.cancelled", caller.TenantId, caller.UserId, confirmation.RunId, new()
        {
            ["confirmationId"] = confirmation.Id,
            ["deliveryId"] = made.Id,
            ["channel"] = made.Channel,
            ["recipientMasked"] = made.RecipientMasked,
            ["fileId"] = made.FileId,
            ["reason"] = reason,
        }, ct);
        if (reason is null)
        {
            queue.Enqueue(made.Id);
        }

        return DecisionOf(confirmation.Id, made, language);
    }

    public async Task<DeliveryRef> DeliverScheduledAsync(ScheduledDeliveryRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var now = clock.GetUtcNow();
        var contact = await store.GetContactAsync(AgentDbScope.Tenant(request.TenantId), request.ContactId, ct);
        if (contact is null || contact.TenantId != request.TenantId || contact.UserId != request.UserId || contact.Channel != request.Channel)
        {
            throw new DeliveryException(DeliveryErrors.RecipientNotAllowed, "The contact is not one of the owner of the schedule.");
        }

        var file = request.FileId is null ? null : await store.GetFileAsync(AgentDbScope.Tenant(request.TenantId), request.FileId, ct);
        var settings = registry.TryGetById(request.TenantId, out var tenant) ? tenant.Settings.Delivery : TenantSettings.Default.Delivery;
        string mode;
        TemplateChoice? template = null;
        string? refused = null;
        if (request.Channel == Channels.Email)
        {
            var chosen = file is null ? EmailRules.Attachment : EmailRules.ModeOf(file.Size, file.ContainsPii, emailOptions.Value.AttachMaxBytes);

            // A large file with personal data gets no link (BR-DLV-E10-44, DR-0132): the delivery is cancelled, never sent.
            refused = chosen is null ? DeliveryErrors.TooLargeForEmail : null;
            mode = chosen ?? EmailRules.Link;
        }
        else
        {
            var link = settings.WhatsAppMode == "link" && file is { ContainsPii: false };
            template = Templates.Select(request.Content.Tier, link, noData: file is null, request.Language);
            mode = file is null ? "template" : link ? "template_link" : "document";
        }

        var payload = new DeliveryPayload(
            request.Channel, contact.Id, file?.Id ?? "", file?.Format ?? "", mode, template?.Name, template?.Language, ReplyLanguages.TagOf(request.Language),
            contact.Masked, file?.Name ?? "", file?.Size ?? 0, request.Content.Tier == 3, request.Channel == Channels.Email ? email.Provider : "whatsapp", request.Content);
        var reason = refused ?? await RecheckAsync(request.TenantId, request.UserId, payload, checkLimit: false, now, ct);
        var (row, created) = await store.InsertDeliveryAsync(
            new(request.TenantId, request.UserId, request.RunId, request.ScheduleId, request.ScheduleRunId, null, request.Channel, contact.Id, contact.Masked,
                file?.Id, mode, template?.Name, template?.Language, payload.Language, JsonSerializer.Serialize(request.Content, Json),
                reason is null ? DeliveryStatus.Queued : DeliveryStatus.Cancelled, reason, payload.Provider, $"sr:{request.ScheduleRunId:D}:{request.Channel}"),
            now,
            ct);
        if (created && row.Status == DeliveryStatus.Queued)
        {
            queue.Enqueue(row.Id);
        }

        return new(row.Id, row.Status, row.StatusReason);
    }

    /// <summary>
    /// The checks before a delivery is queued and before each attempt (BR-DLV-E10-06): tenant, contact, opt-in, file,
    /// template. Null when all pass, else the reason.
    /// </summary>
    internal async Task<string?> RecheckAsync(Guid tenantId, string userId, DeliveryPayload payload, bool checkLimit, DateTimeOffset now, CancellationToken ct)
    {
        if (!registry.TryGetById(tenantId, out var tenant) || tenant.Status != TenantStatus.Enabled)
        {
            return DeliveryErrors.TenantDisabled;
        }

        var contact = await store.GetContactAsync(AgentDbScope.Tenant(tenantId), payload.ContactId, ct);
        if (contact is not { IsUsable: true })
        {
            return DeliveryErrors.ContactInactive;
        }

        if (payload.Channel == Channels.WhatsApp && !contact.IsOptedIn)
        {
            return DeliveryErrors.OptedOut;
        }

        if (payload.FileId is { Length: > 0 } fileId && (await store.GetFileAsync(AgentDbScope.Tenant(tenantId), fileId, ct))?.IsUsable(now) != true)
        {
            return DeliveryErrors.FileExpired;
        }

        if (payload.TemplateName is { } name && !await IsTemplateUsableAsync(new(name, payload.TemplateLanguage ?? "en", false), ct))
        {
            return DeliveryErrors.TemplatePaused;
        }

        if (checkLimit)
        {
            try
            {
                await CheckLimitAsync(tenantId, userId, now, ct);
            }
            catch (DeliveryException)
            {
                return DeliveryErrors.LimitReached;
            }
        }

        return null;
    }

    /// <summary>
    /// A template may be used when its row says APPROVED, UTILITY and not paused (BR-DLV-E10-24). In Stub mode a template
    /// that was never synced counts as approved.
    /// </summary>
    internal async Task<bool> IsTemplateUsableAsync(TemplateChoice template, CancellationToken ct) =>
        await store.GetTemplateAsync(template.Name, template.Language, ct) is { } row ? row.IsUsable : !whatsAppOptions.Value.IsLive;

    private async Task CheckLimitAsync(Guid tenantId, string userId, DateTimeOffset now, CancellationToken ct)
    {
        var india = now.ToOffset(India);
        var dayStart = new DateTimeOffset(india.Year, india.Month, india.Day, 0, 0, 0, India);
        var (user, tenant) = await store.CountTodayAsync(tenantId, userId, dayStart, ct);
        if (user >= options.Value.MaxPerUserPerDay || tenant >= options.Value.MaxPerTenantPerDay)
        {
            throw new DeliveryException(DeliveryErrors.LimitReached, "The daily limit of deliveries is reached. The user can download the file in the app or try tomorrow.");
        }
    }

    private async Task<ConfirmationDecision> StoredAsync(ConfirmationRow confirmation, ReplyLanguage language, CancellationToken ct)
    {
        var delivery = await store.FindByIdempotencyAsync(confirmation.TenantId, "cf:" + confirmation.Id, ct);
        return delivery is null
            ? new(confirmation.Id, "approved", null, null, null, data.Text(language, "approved"))
            : DecisionOf(confirmation.Id, delivery, language);
    }

    private ConfirmationDecision DecisionOf(string confirmationId, DeliveryRow delivery, ReplyLanguage language) => new(
        confirmationId,
        "approved",
        delivery.Id,
        delivery.Status,
        delivery.Status == DeliveryStatus.Cancelled ? delivery.StatusReason : null,
        delivery.Status == DeliveryStatus.Cancelled
            ? data.Text(language, "cancelled", ("reason", data.Text(language, "reason_" + delivery.StatusReason)))
            : data.Text(language, "approved"));

    internal static ReplyLanguage LanguageOf(string? tag) => tag switch
    {
        "hi" => ReplyLanguage.Hindi,
        "hi-Latn" => ReplyLanguage.Hinglish,
        _ => ReplyLanguage.English,
    };

    private static string PeriodText(DateOnly from, DateOnly to) =>
        from == to ? IndianFormatter.Date(from) : $"{IndianFormatter.Date(from)} to {IndianFormatter.Date(to)}";
}

/// <summary>The tool <c>propose_delivery</c>: checks, makes the file and gives a card; never sends (FR-DLV-003).</summary>
internal sealed class ProposeDeliveryTool(Lazy<IDeliverer> deliverer) : IToolBackend
{
    public string Name => "propose_delivery";

    public async Task<ToolResult> ExecuteAsync(ToolCall toolCall, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(toolCall);
        var arguments = toolCall.Arguments;
        FileFormat? format = arguments.TryGetProperty("format", out var value) ? value.Deserialize<FileFormat>() : null;
        var request = new DeliveryRequest(
            arguments.GetProperty("channel").GetString()!,
            arguments.GetProperty("recipient").GetString()!,
            format,
            arguments.TryGetProperty("resultRef", out var reference) ? reference.GetString()! : "last");
        try
        {
            var proposal = await deliverer.Value.ProposeAsync(toolCall, request, ct);
            return ToolResult.Success(new JsonObject
            {
                ["confirmationId"] = proposal.Card.ConfirmationId,
                ["summary"] = proposal.Card.Summary,
                ["status"] = "awaiting_confirmation",
            }) with { Confirmation = proposal.Card };
        }
        catch (DeliveryException ex)
        {
            return ToolResult.Failure(new(ex.Code, ex.Message, ex.Code == DeliveryErrors.RecipientNotAllowed ? "/recipient" : null, [], ex.Retryable));
        }
        catch (ExportException ex)
        {
            return ToolResult.Failure(new(ex.Code, ex.Message, ex.Formats.Count > 0 ? "/format" : "/resultRef", ex.Formats, ex.Retryable));
        }
    }
}
