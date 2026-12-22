using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Text.Json;
using Colorfly.Agent.Core.AgentLoop;
using Colorfly.Agent.Core.Audit;
using Colorfly.Agent.Core.Delivery;
using Colorfly.Agent.Core.Exports;
using Colorfly.Agent.Core.Jobs;
using Colorfly.Agent.Core.Runs.Events;
using Colorfly.Agent.Core.Schedules;
using Colorfly.Agent.Infrastructure.Runs;
using Hangfire;
using Hangfire.Common;
using Hangfire.SqlServer;
using Hangfire.States;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Colorfly.Agent.Infrastructure.Delivery;

/// <summary>Where the job <c>SendDelivery</c> goes: the Hangfire queue <c>deliveries</c>, or a test.</summary>
internal interface IDeliveryQueue
{
    void Enqueue(Guid deliveryId);

    void Schedule(Guid deliveryId, TimeSpan delay);
}

/// <summary>Hangfire on the agent database, schema <c>hangfire</c>. Automatic retries are off: the job retries itself (BR-DLV-E10-62).</summary>
internal sealed class HangfireDeliveryQueue(Lazy<JobStorage> storage) : IDeliveryQueue
{
    public const string Queue = "deliveries";

    private readonly Lazy<BackgroundJobClient> client = new(() => new(storage.Value));

    public void Enqueue(Guid deliveryId) =>
        client.Value.Create(Job.FromExpression<DeliveryJob>(job => job.RunAsync(deliveryId, CancellationToken.None), Queue), new EnqueuedState(Queue));

    public void Schedule(Guid deliveryId, TimeSpan delay) =>
        client.Value.Create(Job.FromExpression<DeliveryJob>(job => job.RunAsync(deliveryId, CancellationToken.None), Queue), new ScheduledState(delay));

    public static JobStorage StorageOf(string? connectionString) => new SqlServerStorage(
        connectionString ?? throw new InvalidOperationException("ConnectionStrings:AgentDb is missing."),
        new SqlServerStorageOptions
        {
            SchemaName = "hangfire",
            PrepareSchemaIfNecessary = false, // the migrator installs it
            SqlClientFactory = Microsoft.Data.SqlClient.SqlClientFactory.Instance,
            QueuePollInterval = TimeSpan.FromSeconds(1),
        });
}

/// <summary>Audit, thread notices, admin alerts and metrics of deliveries. Recipients appear only masked.</summary>
internal sealed partial class DeliveryEvents(IAuditLog audit, DeliveryStore store, DeliveryClock clock, IMeterFactory meters, ILogger<DeliveryEvents> logger)
{
    private readonly Counter<long> deliveries = meters.Create(new MeterOptions("Colorfly.Agent")).CreateCounter<long>("colorfly.deliveries");
    private readonly Counter<long> attempts = meters.Create(new MeterOptions("Colorfly.Agent")).CreateCounter<long>("colorfly.delivery_attempts");
    private readonly Counter<long> alerts = meters.Create(new MeterOptions("Colorfly.Agent")).CreateCounter<long>("colorfly.alerts");
    private readonly Counter<long> rejected = meters.Create(new MeterOptions("Colorfly.Agent")).CreateCounter<long>("colorfly.webhook_rejected");

    public Task AuditAsync(string type, Guid? tenantId, string actor, string? runId, Dictionary<string, object?> payload, CancellationToken ct) =>
        audit.WriteEventAsync(new AuditEvent(type, actor, AuditOutcome.Succeeded) { TenantId = tenantId, OriginRunId = runId, Payload = payload }, ct);

    /// <summary>A <c>colorfly.notice</c> behind the answer of the run that proposed the delivery.</summary>
    public Task NoticeAsync(DeliveryRow delivery, NoticeLevel level, NoticeCode code, string text, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(delivery);
        if (delivery.RunId is null)
        {
            return Task.CompletedTask; // schedules notify through E11
        }

        var part = new NoticePart(level, code, Core.Text.SafeText.Cut(text, 300));
        return store.AppendPartAsync(delivery.TenantId, delivery.RunId, part.EventName, part.Text, JsonSerializer.Serialize(part, DeliveryService.Json), ct);
    }

    /// <summary>An alert for the admins, at most one per rule and tenant per hour (BR-DLV-E10-64). Mail to them comes with E13.</summary>
    public async Task AlertAsync(string rule, Guid tenantId, string detail, CancellationToken ct)
    {
        if (await store.TryAlertAsync(rule, tenantId, clock.GetUtcNow(), ct))
        {
            LogAlert(rule, tenantId, detail);
            alerts.Add(1, new KeyValuePair<string, object?>("rule", rule));
            await AuditAsync("alert.raised", tenantId == Guid.Empty ? null : tenantId, "system", null, new() { ["rule"] = rule, ["detail"] = SafeError.Of(detail) }, ct);
        }
    }

    public void CountDelivery(string channel, DeliveryStatus status) =>
        deliveries.Add(1, new("channel", channel), new("status", DeliveryStatuses.ExternalOf(status)));

    public void CountAttempt(string channel, bool transient) => attempts.Add(1, new("channel", channel), new("transient", transient));

    public void CountRejectedWebhook() => rejected.Add(1);

    [LoggerMessage(EventId = 10201, EventName = "alert.raised", Level = LogLevel.Warning, Message = "Alert {rule} for tenant {tenantId}: {detail}")]
    private partial void LogAlert(string rule, Guid tenantId, string detail);
}

/// <summary>
/// The job <c>SendDelivery(deliveryId)</c> (UC-DLV-01 steps 5-9, UC-DLV-02, UC-DLV-04). It reads the address only here,
/// decrypted, and never writes it anywhere.
/// </summary>
internal sealed partial class DeliveryJob(
    DeliveryStore store,
    DeliveryService service,
    DeliveryKeys keys,
    DeliveryData data,
    SignedLinks links,
    MimeBuilder mime,
    IEmailSender email,
    IWhatsAppClient whatsApp,
    IFileStore files,
    IDeliveryQueue queue,
    DeliveryEvents events,
    ISchedulePauses schedules,
    DeliveryClock clock,
    IOptions<DeliveryOptions> options,
    IOptions<WhatsAppOptions> whatsAppOptions,
    ILogger<DeliveryJob> logger)
{
    /// <summary>Sending works on the deliveries of every tenant, by id (FR-SEC-009, BR-SEC-E15-13).</summary>
    private static readonly SystemJob Job = SystemJob.DeliverySend;

    private const int MaxAttempts = 4;

    /// <summary><c>last_error_code</c> of an attempt that was cut off.</summary>
    internal const string Interrupted = "INTERRUPTED";

    [AutomaticRetry(Attempts = 0)]
    [Queue(HangfireDeliveryQueue.Queue)]
    public async Task RunAsync(Guid deliveryId, CancellationToken ct)
    {
        if (await store.GetDeliveryAsync(Job, deliveryId, ct) is not { Status: DeliveryStatus.Queued or DeliveryStatus.RetryScheduled } delivery)
        {
            return; // done, cancelled, or another worker has it
        }

        var payload = PayloadOf(delivery);
        var now = clock.GetUtcNow();
        if (await service.RecheckAsync(delivery.TenantId, delivery.UserId, payload, checkLimit: false, now, ct) is { } reason)
        {
            await StopAsync(delivery, reason == DeliveryErrors.TemplatePaused ? DeliveryStatus.Failed : DeliveryStatus.Cancelled, reason, null, null, ct);
            return;
        }

        var contact = (await store.GetContactAsync(Of(delivery), delivery.ContactId, ct))!; // the re-check passed: not deleted, so it has its ciphertext
        if (delivery.Channel == Channels.WhatsApp && await OverDailyLimitAsync(contact, now, ct))
        {
            var wait = TimeSpan.FromHours(1);
            if (await store.MoveAsync(Of(delivery), delivery.Id, [DeliveryStatus.Queued, DeliveryStatus.RetryScheduled], DeliveryStatus.RetryScheduled, "job",
                DeliveryErrors.DailyUniqueLimit, now, new() { NextAttemptAt = now + wait, Reason = DeliveryErrors.DailyUniqueLimit }, ct) is not null)
            {
                queue.Schedule(delivery.Id, wait);
                await events.AlertAsync("whatsapp.daily_limit", Guid.Empty, "The daily limit of unique WhatsApp recipients is reached.", ct);
            }

            return;
        }

        if (!await store.TryStartAsync(Of(delivery), delivery.Id, delivery.Attempts, now, ct))
        {
            return; // another worker was faster (BR-DLV-E10-63)
        }

        var attempt = delivery.Attempts + 1;
        if (delivery.AmbiguousRetry)
        {
            LogPossibleDuplicate(delivery.Id, attempt);
        }

        using var span = AgentTelemetry.Source.StartActivity("dlv.send");
        span?.SetTag("colorfly.delivery.channel", delivery.Channel).SetTag("colorfly.delivery.provider", delivery.Provider).SetTag("colorfly.delivery.attempt", attempt);
        ProviderResult result;
        try
        {
            result = delivery.Channel == Channels.Email
                ? await SendEmailAsync(delivery, payload, contact, ct)
                : await SendWhatsAppAsync(delivery, payload, contact, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            result = ProviderResult.Failed(SendFailure.Transient, "INTERNAL", ex.GetType().Name);
        }

        span?.SetTag("colorfly.delivery.outcome", result.Failure?.ToString() ?? "accepted");
        await FinishAsync(delivery, attempt, result, ct);
    }

    /// <summary>
    /// The upkeep of lost jobs (run by <see cref="DeliveryMaintenance"/>): stale Queued and overdue RetryScheduled deliveries
    /// go to the queue again; a send cut off in Sending is tried again as ambiguous (BR-DLV-E10-63), or is Failed when it was
    /// the last attempt (UC-DLV-04 steps 2 and 5). The attempt that was cut off counts.
    /// </summary>
    internal async Task RecoverAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        foreach (var id in await store.TakeWaitingAsync(Job, now, ct))
        {
            queue.Enqueue(id);
        }

        foreach (var delivery in await store.ListInterruptedAsync(Job, now, ct))
        {
            LogInterrupted(delivery.Id, delivery.Attempts);
            var result = ProviderResult.Failed(SendFailure.Transient, Interrupted, "The attempt was cut off; the provider may have the message.", ambiguous: true);
            var since = now - DeliveryStore.StaleAfter;
            events.CountAttempt(delivery.Channel, transient: true);
            if (delivery.Attempts >= MaxAttempts)
            {
                await StopAsync(delivery, DeliveryStatus.Failed, null, result, since, ct);
                continue;
            }

            if (await store.MoveAsync(Of(delivery), delivery.Id, [DeliveryStatus.Sending], DeliveryStatus.RetryScheduled, "job", Interrupted, now, new()
            {
                NextAttemptAt = now,
                Ambiguous = true,
                ErrorCode = result.ErrorCode,
                ErrorMessage = result.ErrorMessage,
                UnchangedSince = since,
            }, ct) is not null)
            {
                queue.Enqueue(delivery.Id);
            }
        }
    }

    private async Task FinishAsync(DeliveryRow delivery, int attempt, ProviderResult result, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var language = DeliveryService.LanguageOf(delivery.Language);
        if (result.Failure is null)
        {
            await store.MoveAsync(Of(delivery), delivery.Id, [DeliveryStatus.Sending], DeliveryStatus.Sent, "job", null, now, new() { ProviderMsgId = result.ProviderMsgId }, ct);
            events.CountAttempt(delivery.Channel, transient: false);
            events.CountDelivery(delivery.Channel, DeliveryStatus.Sent);
            await events.AuditAsync("delivery.sent", delivery.TenantId, "system", delivery.RunId, Payload(delivery), ct);
            await events.NoticeAsync(delivery, NoticeLevel.Info, NoticeCode.DeliverySent, data.Text(language, "sent", ("recipient", delivery.RecipientMasked)), ct);
            return;
        }

        events.CountAttempt(delivery.Channel, result.Failure == SendFailure.Transient);
        var delays = options.Value.Retry.Delays;
        if (result.Failure == SendFailure.Transient && attempt < MaxAttempts)
        {
            var wait = TimeSpan.FromMinutes(delays[Math.Min(attempt, delays.Count) - 1]);
            await store.MoveAsync(Of(delivery), delivery.Id, [DeliveryStatus.Sending], DeliveryStatus.RetryScheduled, "job", result.ErrorCode, now, new()
            {
                NextAttemptAt = now + wait,
                Ambiguous = result.Ambiguous,
                ErrorCode = result.ErrorCode,
                ErrorMessage = result.ErrorMessage,
            }, ct);
            queue.Schedule(delivery.Id, wait);
            return;
        }

        var templatePaused = false;
        if (result.Failure == SendFailure.Template && delivery.TemplateName is { } template
            && await store.PauseTemplateAsync(template, delivery.TemplateLanguage ?? "en", $"error {result.ErrorCode}", now, ct))
        {
            templatePaused = true;
            await events.AuditAsync("template.paused", null, "system", null, new() { ["template"] = template, ["reason"] = result.ErrorCode }, ct);
            await events.AlertAsync("whatsapp.template_paused", Guid.Empty, $"Template {template} was paused after error {result.ErrorCode}.", ct);
        }

        await StopAsync(delivery with { Status = DeliveryStatus.Sending }, DeliveryStatus.Failed, null, result, null, ct);
        if (templatePaused)
        {
            await schedules.PauseForAsync(PauseCause.TemplatePaused, Guid.Empty, null, ct); // E11 §3.5, after the delivery has its end
        }
    }

    /// <summary>Failed or cancelled, with a notice for the user, and for a failure an admin alert (UC-DLV-04 step 6).</summary>
    private async Task StopAsync(
        DeliveryRow delivery, DeliveryStatus to, string? reason, ProviderResult? result, DateTimeOffset? unchangedSince, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        if (await store.MoveAsync(Of(delivery), delivery.Id, [delivery.Status], to, "job", reason ?? result?.ErrorCode, now, new()
        {
            Reason = reason,
            ErrorCode = result?.ErrorCode ?? reason,
            ErrorMessage = result?.ErrorMessage,
            UnchangedSince = unchangedSince,
        }, ct) is null)
        {
            return;
        }

        var language = DeliveryService.LanguageOf(delivery.Language);
        events.CountDelivery(delivery.Channel, to);
        var payload = Payload(delivery);
        payload["reason"] = reason ?? result?.ErrorCode;
        await events.AuditAsync(to == DeliveryStatus.Failed ? "delivery.failed" : "delivery.cancelled", delivery.TenantId, "system", delivery.RunId, payload, ct);
        await events.NoticeAsync(
            delivery,
            NoticeLevel.Warning,
            NoticeCode.DeliveryFailed,
            to == DeliveryStatus.Failed
                ? data.Text(language, "failed", ("recipient", delivery.RecipientMasked))
                : data.Text(language, "cancelled", ("reason", data.Text(language, "reason_" + reason))),
            ct);
        if (to == DeliveryStatus.Failed)
        {
            await events.AlertAsync("delivery.failed", delivery.TenantId, $"Delivery {delivery.Id} by {delivery.Channel} failed: {reason ?? result?.ErrorCode}.", ct);
        }
    }

    private async Task<ProviderResult> SendEmailAsync(DeliveryRow delivery, DeliveryPayload payload, ContactRow contact, CancellationToken ct)
    {
        var file = delivery.FileId is null ? null : await store.GetFileAsync(Of(delivery), delivery.FileId, ct);
        byte[]? attachment = null;
        string? link = null;
        if (file is not null && delivery.Mode == EmailRules.Attachment)
        {
            attachment = await ReadAsync(file, ct);
            if (attachment is null)
            {
                return ProviderResult.Failed(SendFailure.Permanent, "FILE_MISSING", "The bytes of the file are gone.");
            }
        }
        else if (file is not null)
        {
            link = UrlOf("f", links.ForFile(file, clock.GetUtcNow()));
        }

        var unsubscribe = delivery is { ScheduleId: { } schedule } ? UrlOf("u", links.ForUnsubscribe(delivery.TenantId, schedule, contact.Id)) : null;
        var message = mime.Build(
            delivery.Id,
            payload.Content,
            DeliveryService.LanguageOf(delivery.Language),
            new(keys.Unprotect(contact.AddressEnc!), file?.Name, attachment, file?.Mime, link, file?.ExpiresAt, unsubscribe),
            clock.GetUtcNow());
        return await email.SendAsync(message, ct);
    }

    private async Task<ProviderResult> SendWhatsAppAsync(DeliveryRow delivery, DeliveryPayload payload, ContactRow contact, CancellationToken ct)
    {
        var template = data.Templates.Get(delivery.TemplateName ?? Templates.Document);
        var file = delivery.FileId is null ? null : await store.GetFileAsync(Of(delivery), delivery.FileId, ct);
        string? mediaId = null;
        string? token = null;
        try
        {
            if (template.Header == "DOCUMENT" && file is not null)
            {
                var now = clock.GetUtcNow();
                if (delivery is { MediaId: { } media, MediaUploadedAt: { } uploaded } && uploaded > now.AddDays(-options.Value.MediaReuseDays))
                {
                    mediaId = media; // the same media on every attempt
                }
                else
                {
                    var bytes = await ReadAsync(file, ct);
                    if (bytes is null)
                    {
                        return ProviderResult.Failed(SendFailure.Permanent, "FILE_MISSING", "The bytes of the file are gone.");
                    }

                    mediaId = await whatsApp.UploadMediaAsync(bytes, file.Name, file.Mime, ct);
                    await store.SetMediaAsync(Of(delivery), delivery.Id, mediaId, now, ct);
                }
            }
            else if (delivery.Mode == "template_link" && file is not null)
            {
                token = links.ForFile(file, clock.GetUtcNow(), LinkPurpose.WhatsApp);
            }

            var components = TemplateMessages.ComponentsOf(template, payload.Content, mediaId, file?.Name, token, file?.ExpiresAt);
            var wamid = await whatsApp.SendTemplateAsync(
                Core.Delivery.Addresses.NormalizePhone(keys.Unprotect(contact.AddressEnc!))!, template.Name, delivery.TemplateLanguage ?? "en", components, ct);
            return ProviderResult.Accepted(wamid);
        }
        catch (WhatsAppException ex)
        {
            return ProviderResult.Failed(
                ProviderErrors.WhatsApp(ex.Code, ex.HttpStatus, data.Errors),
                ex.Code?.ToString(CultureInfo.InvariantCulture) ?? (ex.HttpStatus is { } status ? $"HTTP_{status}" : "NETWORK"),
                ex.Message,
                ex.Ambiguous);
        }
    }

    // Once the row is read, the job works on the connection of its tenant; only finding the row and the limit of the
    // number, which is shared by every tenant, take the system connection.
    private static AgentDbScope Of(DeliveryRow delivery) => AgentDbScope.Tenant(delivery.TenantId);

    private async Task<bool> OverDailyLimitAsync(ContactRow contact, DateTimeOffset now, CancellationToken ct) =>
        await store.WindowOfAsync(contact.AddressHash, now, ct) is null
        && await store.CountRecentRecipientsAsync(Job, contact.AddressHash, now, ct) >= whatsAppOptions.Value.DailyUniqueLimit;

    private async Task<byte[]?> ReadAsync(FileRow file, CancellationToken ct)
    {
        await using var stream = files.Open(file.StorageRef);
        if (stream is null)
        {
            return null;
        }

        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer, ct);
        return buffer.ToArray();
    }

    private string UrlOf(string kind, string token) => $"{options.Value.PublicBaseUrl.TrimEnd('/')}/{kind}/{token}";

    private static DeliveryPayload PayloadOf(DeliveryRow delivery) => new(
        delivery.Channel, delivery.ContactId, delivery.FileId ?? "", "", delivery.Mode, delivery.TemplateName, delivery.TemplateLanguage, delivery.Language,
        delivery.RecipientMasked, "", 0, false, delivery.Provider, JsonSerializer.Deserialize<DeliveryContent>(delivery.ContentJson, DeliveryService.Json)!);

    private static Dictionary<string, object?> Payload(DeliveryRow delivery) => new()
    {
        ["deliveryId"] = delivery.Id,
        ["confirmationId"] = delivery.ConfirmationId,
        ["fileId"] = delivery.FileId,
        ["channel"] = delivery.Channel,
        ["recipientMasked"] = delivery.RecipientMasked,
    };

    [LoggerMessage(EventId = 10203, EventName = "delivery.interrupted", Level = LogLevel.Warning,
        Message = "Delivery {deliveryId} was cut off in attempt {attempt}; it is tried again or failed")]
    private partial void LogInterrupted(Guid deliveryId, int attempt);

    [LoggerMessage(EventId = 10202, EventName = "delivery.possible_duplicate", Level = LogLevel.Warning,
        Message = "Delivery {deliveryId} attempt {attempt} follows a timeout: the provider may have the message twice")]
    private partial void LogPossibleDuplicate(Guid deliveryId, int attempt);
}
