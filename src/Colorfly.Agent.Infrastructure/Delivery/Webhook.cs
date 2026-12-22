using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Colorfly.Agent.Core.AgentLoop;
using Colorfly.Agent.Core.Delivery;
using Colorfly.Agent.Core.Exports;
using Colorfly.Agent.Core.Jobs;
using Colorfly.Agent.Core.Language;
using Colorfly.Agent.Core.Runs.Events;
using Colorfly.Agent.Core.Schedules;
using Colorfly.Agent.Core.Tenancy;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Colorfly.Agent.Infrastructure.Delivery;

/// <summary>
/// The webhooks of Meta (UC-DLV-03): statuses of messages, messages of users and changes of templates. Inbound text is
/// never given to the model; it is only matched against the STOP words.
/// </summary>
internal sealed partial class WhatsAppWebhook(
    DeliveryStore store,
    DeliveryKeys keys,
    DeliveryData data,
    DeliveryEvents events,
    WhatsAppReplies replies,
    IScheduleUnsubscriber schedules,
    ISchedulePauses pauses,
    DeliveryClock clock,
    IOptions<WhatsAppOptions> options,
    ILogger<WhatsAppWebhook> logger) : IWhatsAppWebhook
{
    private const string SignaturePrefix = "sha256=";

    /// <summary>
    /// How long after the start of a WhatsApp send a status of an unknown wamid is answered with 500 instead of 200: the
    /// wamid may not be saved yet. A send ends within seconds (timeouts of 10 s and 60 s).
    /// </summary>
    internal static readonly TimeSpan EarlyStatusWindow = TimeSpan.FromMinutes(5);

    /// <summary>Set by tests to make the next event fail after the signature check (TC-DLV-050).</summary>
    internal Func<string, Exception?>? Fault { get; set; }

    public string? Verify(string? mode, string? verifyToken, string? challenge) =>
        mode == "subscribe" && options.Value.VerifyToken is { Length: > 0 } expected && verifyToken is not null
        && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(verifyToken))
            ? challenge ?? ""
            : null;

    public bool IsSigned(ReadOnlySpan<byte> body, string? signatureHeader)
    {
        if (options.Value.AppSecret is not { Length: > 0 } secret || signatureHeader is null || !signatureHeader.StartsWith(SignaturePrefix, StringComparison.Ordinal))
        {
            return false;
        }

        byte[] given;
        try
        {
            given = Convert.FromHexString(signatureHeader.AsSpan(SignaturePrefix.Length));
        }
        catch (FormatException)
        {
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), body), given);
    }

    public void Rejected(string reason)
    {
        events.CountRejectedWebhook();
        LogRejected(reason);
    }

    public async Task ProcessAsync(ReadOnlyMemory<byte> body, CancellationToken ct)
    {
        using var span = AgentTelemetry.Source.StartActivity("dlv.webhook");
        using var document = JsonDocument.Parse(body);
        var count = 0;
        foreach (var entry in Items(document.RootElement, "entry"))
        {
            foreach (var change in Items(entry, "changes"))
            {
                var field = Text(change, "field");
                span?.SetTag("colorfly.webhook.field", field);
                if (!change.TryGetProperty("value", out var value))
                {
                    continue;
                }

                switch (field)
                {
                    case "messages":
                        foreach (var status in Items(value, "statuses"))
                        {
                            count++;
                            await OnceAsync($"st:{Text(status, "id")}:{Text(status, "status")}", () => OnStatusAsync(status, ct), ct);
                        }

                        foreach (var message in Items(value, "messages"))
                        {
                            count++;
                            await OnceAsync($"in:{Text(message, "id")}", () => OnInboundAsync(message, ct), ct);
                        }

                        break;
                    case "message_template_status_update" or "template_category_update":
                        count++;
                        await OnceAsync(
                            $"tp:{Text(value, "message_template_id")}:{Text(value, "event") ?? Text(value, "new_category")}:{Text(entry, "time") ?? Text(entry, "id")}",
                            () => OnTemplateAsync(value, ct),
                            ct);
                        break;
                }
            }
        }

        span?.SetTag("colorfly.webhook.count", count);
    }

    /// <summary>Handles an event once (BR: dedupe by key); after a failure the key is forgotten, so that the retry of Meta works.</summary>
    private async Task OnceAsync(string key, Func<Task> handle, CancellationToken ct)
    {
        if (!await store.TryReceiveAsync(key, clock.GetUtcNow(), ct))
        {
            return;
        }

        try
        {
            if (Fault?.Invoke(key) is { } fault)
            {
                throw fault;
            }

            await handle();
        }
        catch
        {
            await store.ForgetReceiptAsync(key, CancellationToken.None);
            throw;
        }
    }

    /// <summary>Sent → Delivered → Read; a lower rank never replaces a higher one (BR-DLV-E10-50).</summary>
    private async Task OnStatusAsync(JsonElement status, CancellationToken ct)
    {
        var wamid = Text(status, "id") ?? "";
        var now = clock.GetUtcNow();
        if (await store.FindByProviderIdAsync(SystemJob.DeliveryWebhook, wamid, ct) is not { } delivery)
        {
            var state = Text(status, "status") ?? "";
            if (await store.IsWhatsAppSendingAsync(SystemJob.DeliveryWebhook, now - EarlyStatusWindow, ct))
            {
                // Meta may call before the job has saved the wamid of its send: handled when Meta sends it again.
                LogEarlyStatus(state);
                throw new WebhookTooEarlyException("A status came before the message id of a send in progress was saved.");
            }

            LogUnknownStatus(state); // UC-DLV-03 E1
            return;
        }

        switch (Text(status, "status"))
        {
            case "delivered":
                await store.MoveAsync(SystemJob.DeliveryWebhook, delivery.Id, [DeliveryStatus.Sent], DeliveryStatus.Delivered, "webhook", null, now, DeliveryChange.None, ct);
                break;
            case "read":
                await store.MoveAsync(SystemJob.DeliveryWebhook, delivery.Id, [DeliveryStatus.Sent, DeliveryStatus.Delivered], DeliveryStatus.Read, "webhook", null, now, DeliveryChange.None, ct);
                break;
            case "failed":
                var error = Items(status, "errors").FirstOrDefault();
                var code = error.ValueKind == JsonValueKind.Object && error.TryGetProperty("code", out var number) && number.TryGetInt32(out var value)
                    ? value.ToString(CultureInfo.InvariantCulture)
                    : "UNKNOWN";
                var moved = await store.MoveAsync(SystemJob.DeliveryWebhook, delivery.Id, [DeliveryStatus.Sent], DeliveryStatus.Failed, "webhook", code, now, new()
                {
                    ErrorCode = code,
                    ErrorMessage = error.ValueKind == JsonValueKind.Object ? SafeError.Of(Text(error, "title") ?? Text(error, "message")) : null,
                }, ct);
                if (moved is null)
                {
                    LogLateFailure(delivery.Id, code); // after Delivered or Read: logged and ignored
                    break;
                }

                var language = DeliveryService.LanguageOf(delivery.Language);
                events.CountDelivery(delivery.Channel, DeliveryStatus.Failed);
                await events.AuditAsync("delivery.failed", delivery.TenantId, "system", delivery.RunId, new()
                {
                    ["deliveryId"] = delivery.Id, ["channel"] = delivery.Channel, ["recipientMasked"] = delivery.RecipientMasked, ["reason"] = code,
                }, ct);
                await events.NoticeAsync(delivery, NoticeLevel.Warning, NoticeCode.DeliveryFailed, data.Text(language, "failed", ("recipient", delivery.RecipientMasked)), ct);
                await events.AlertAsync("delivery.failed", delivery.TenantId, $"Delivery {delivery.Id} by WhatsApp failed: {code}.", ct);
                break;
            default:
                break; // "sent" on a row that is Sent already changes nothing
        }
    }

    /// <summary>A message of a user: the 24-hour window, STOP, or the one auto-reply of the day (BR-DLV-E10-11 to 16).</summary>
    private async Task OnInboundAsync(JsonElement message, CancellationToken ct)
    {
        if (Addresses.NormalizePhone("+" + Text(message, "from")) is not { } phone)
        {
            return;
        }

        var hash = keys.HashOf(phone);
        var now = clock.GetUtcNow();
        await store.TouchWindowAsync(hash, now, ct);
        var text = message.TryGetProperty("text", out var body) ? Text(body, "body") : null;
        var payload = message.TryGetProperty("button", out var button) ? Text(button, "payload")
            : message.TryGetProperty("interactive", out var interactive) && interactive.TryGetProperty("button_reply", out var reply) ? Text(reply, "id")
            : null;
        if (data.Stops.IsStop(text, payload))
        {
            var source = payload is not null && data.Stops.IsStop(null, payload) ? "quick_reply" : "stop_keyword";
            var (contacts, cancelled) = await store.OptOutAsync(SystemJob.DeliveryWebhook, hash, source, now, ct);
            foreach (var (tenant, contact) in contacts)
            {
                await schedules.StopWhatsAppAsync(tenant, contact, ct);
            }

            foreach (var tenant in contacts.Select(contact => contact.Tenant).Distinct())
            {
                await events.AuditAsync("contact.opted_out", tenant, "whatsapp", null, new()
                {
                    ["recipientMasked"] = Addresses.MaskPhone(phone),
                    ["contactIds"] = contacts.Where(contact => contact.Tenant == tenant).Select(contact => ContactRefs.Of(contact.Contact)).ToArray(),
                    ["source"] = source,
                    ["cancelledDeliveries"] = cancelled.Count(item => item.Tenant == tenant),
                }, ct);
            }

            replies.Enqueue(new(phone, data.Text(ReplyLanguage.English, "stop_ack")));
            return;
        }

        if (await store.TryTakeAutoReplyAsync(hash, now, ct))
        {
            replies.Enqueue(new(phone, data.Text(ReplyLanguage.English, "auto_reply")));
        }
    }

    /// <summary>A status or category of a template that may not be used pauses it (BR-DLV-E10-27).</summary>
    private async Task OnTemplateAsync(JsonElement value, CancellationToken ct)
    {
        var name = Text(value, "message_template_name");
        if (name is null)
        {
            return;
        }

        var language = Text(value, "message_template_language")?.Split('_')[0];
        var paused = await store.SetTemplateAsync(
            name, language, Text(value, "event"), Text(value, "new_category"), Text(value, "message_template_id"), clock.GetUtcNow(), ct);
        if (paused > 0)
        {
            await events.AuditAsync("template.paused", null, "whatsapp", null, new()
            {
                ["template"] = name, ["status"] = Text(value, "event"), ["category"] = Text(value, "new_category"),
            }, ct);
            await events.AlertAsync("whatsapp.template_paused", Guid.Empty, $"Template {name} was paused by Meta.", ct);
            await pauses.PauseForAsync(PauseCause.TemplatePaused, Guid.Empty, null, ct); // E11 §3.5
        }
    }

    private static JsonElement[] Items(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var items) && items.ValueKind == JsonValueKind.Array
            ? [.. items.EnumerateArray()]
            : [];

    private static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value)
            ? value.ValueKind switch
            {
                JsonValueKind.String => value.GetString(),
                JsonValueKind.Number => value.GetRawText(),
                _ => null,
            }
            : null;

    [LoggerMessage(EventId = 10301, EventName = "webhook.rejected", Level = LogLevel.Warning, Message = "A WhatsApp webhook was refused: {reason}")]
    private partial void LogRejected(string reason);

    [LoggerMessage(EventId = 10302, EventName = "webhook.unknown_message", Level = LogLevel.Information, Message = "A WhatsApp status {status} is for no known delivery")]
    private partial void LogUnknownStatus(string status);

    [LoggerMessage(EventId = 10306, EventName = "webhook.early_status", Level = LogLevel.Information,
        Message = "A WhatsApp status {status} came while a send is in progress; Meta will send it again")]
    private partial void LogEarlyStatus(string status);

    [LoggerMessage(EventId = 10303, EventName = "webhook.late_failure", Level = LogLevel.Information, Message = "Delivery {deliveryId} failed after it was delivered ({code}); ignored")]
    private partial void LogLateFailure(Guid deliveryId, string code);
}

/// <param name="Phone">E.164; never logged.</param>
/// <param name="Text">A fixed text of the platform.</param>
internal sealed record WhatsAppReply(string Phone, string Text);

/// <summary>
/// Free-form answers to users (STOP acknowledgement, auto-reply), sent after the webhook has answered. Only inside the
/// 24-hour window of the number (BR-DLV-E10-14).
/// </summary>
internal sealed partial class WhatsAppReplies(
    DeliveryStore store, DeliveryKeys keys, DeliveryClock clock, IWhatsAppClient client, ILogger<WhatsAppReplies> logger) : BackgroundService
{
    private readonly Channel<WhatsAppReply> pending = Channel.CreateBounded<WhatsAppReply>(new BoundedChannelOptions(1_000) { FullMode = BoundedChannelFullMode.DropOldest });

    public void Enqueue(WhatsAppReply reply) => pending.Writer.TryWrite(reply);

    /// <summary>Sends one text if the window is open. Internal for the tests.</summary>
    internal async Task<bool> SendAsync(WhatsAppReply reply, CancellationToken ct)
    {
        if (await store.WindowOfAsync(keys.HashOf(reply.Phone), clock.GetUtcNow(), ct) is null)
        {
            var masked = Addresses.MaskPhone(reply.Phone);
            LogOutsideWindow(masked);
            return false;
        }

        await client.SendTextAsync(reply.Phone, reply.Text, ct);
        return true;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var reply in pending.Reader.ReadAllAsync(stoppingToken))
            {
                try
                {
                    await SendAsync(reply, stoppingToken);
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    LogFailed(ex.GetType().Name);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // The host stops.
        }
    }

    [LoggerMessage(EventId = 10304, EventName = "whatsapp.reply_outside_window", Level = LogLevel.Information, Message = "No free-form reply to {recipient}: the window is closed")]
    private partial void LogOutsideWindow(string recipient);

    [LoggerMessage(EventId = 10305, EventName = "whatsapp.reply_failed", Level = LogLevel.Warning, Message = "A WhatsApp reply failed: {error}")]
    private partial void LogFailed(string error);
}

/// <summary><c>/f/{token}</c> and <c>/u/{token}</c>.</summary>
internal sealed class DeliveryLinks(
    SignedLinks links,
    DeliveryStore store,
    IFileStore files,
    DeliveryData data,
    DeliveryEvents events,
    IScheduleUnsubscriber unsubscriber,
    ITenantRegistry registry,
    DeliveryClock clock) : IDeliveryLinks
{
    /// <summary>A file id that is never given out: the lookup of a token that failed its signature or its time.</summary>
    private const string NoFile = "fl_00000000000000000000000000";

    public async Task<FileDownload?> OpenFileAsync(string token, string? clientNetwork, CancellationToken ct)
    {
        var now = clock.GetUtcNow();

        // The signature first, then one lookup in every case, also for a bad token (BR-EXP-E09-37), then the checks of
        // UC-EXP-04 step 3: Ready, not expired, no personal data, not revoked, and the tenant enabled.
        var fileId = links.FileOf(token, now);
        var file = await store.GetFileAsync(SystemJob.DeliverySignedLink, fileId ?? NoFile, ct);
        if (fileId is null || file is null || !file.IsUsable(now) || file.ContainsPii
            || !registry.TryGetById(file.TenantId, out var tenant) || tenant.Status != TenantStatus.Enabled)
        {
            return null;
        }

        var content = files.Open(file.StorageRef);
        if (content is null)
        {
            return null;
        }

        await events.AuditAsync("file.downloaded", file.TenantId, file.UserId, null, new()
        {
            ["fileId"] = file.Id,
            ["channel"] = "link",
            ["sizeBytes"] = file.Size,
            ["ipPrefix"] = clientNetwork,
        }, ct);
        return new(file.Name, file.Mime, file.Size, "", content);
    }

    public string UnsubscribePage(string action, bool done) =>
        MiniTemplate.Render(data.UnsubscribePage(), new Dictionary<string, string?> { ["form"] = done ? null : "1", ["done"] = done ? "1" : null, ["action"] = action }, html: true);

    public async Task UnsubscribeAsync(string token, CancellationToken ct)
    {
        if (links.UnsubscribeOf(token) is { } target && await unsubscriber.UnsubscribeEmailAsync(target.TenantId, target.ScheduleId, target.ContactId, ct))
        {
            await events.AuditAsync("schedule.unsubscribed", target.TenantId, "list_unsubscribe", null, new()
            {
                ["scheduleId"] = target.ScheduleId,
                ["contactId"] = ContactRefs.Of(target.ContactId),
                ["source"] = "list_unsubscribe",
            }, ct);
        }
    }
}

/// <summary>Until E11: there are no schedules, so an unsubscribe changes nothing.</summary>
internal sealed class NoSchedules : IScheduleUnsubscriber
{
    public Task<bool> UnsubscribeEmailAsync(Guid tenantId, Guid scheduleId, Guid contactId, CancellationToken ct) => Task.FromResult(false);
}

/// <summary>
/// A process without schedules (the admin CLI): a template change pauses nothing here; the minute job of the service
/// (E11 §3.5) finds it within 60 s.
/// </summary>
internal sealed class NoSchedulePauses : ISchedulePauses
{
    public Task<int> PauseForAsync(PauseCause cause, Guid tenantId, string? userId, CancellationToken ct) => Task.FromResult(0);

    public Task<int> ResumeForAsync(PauseCause cause, Guid tenantId, string? userId, CancellationToken ct) => Task.FromResult(0);
}
