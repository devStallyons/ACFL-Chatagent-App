using Colorfly.Agent.Core.Language;
using Colorfly.Agent.Core.Runs;
using Colorfly.Agent.Core.Runs.Events;
using Colorfly.Agent.Core.Tools;

namespace Colorfly.Agent.Core.Delivery;

/// <summary>
/// Sends files by email and WhatsApp (E10). Addresses never come from the caller: only the contact store has them, and
/// only the job that sends reads them.
/// </summary>
public interface IDeliverer
{
    /// <summary>Checks a <c>propose_delivery</c> call, makes the file and stores a confirmation. Sends nothing (UC-DLV-00).</summary>
    /// <exception cref="DeliveryException">A tool error for the model.</exception>
    /// <exception cref="Exports.ExportException">The file could not be made (E09 codes).</exception>
    Task<DeliveryProposal> ProposeAsync(ToolCall toolCall, DeliveryRequest request, CancellationToken ct);

    /// <summary>The decision of the user on a card (<c>POST /v1/confirmations/{id}</c>). The same decision again gives the same outcome.</summary>
    /// <exception cref="Conversations.NotFoundException">Unknown, or of another user or tenant.</exception>
    /// <exception cref="ConfirmationException">Expired, or decided the other way.</exception>
    Task<ConfirmationDecision> DecideAsync(TenantUserContext caller, string confirmationId, bool approve, CancellationToken ct);

    /// <summary>
    /// A file or a "no data" message of a schedule run (UC-DLV-06, called by E11 without a model). Calling it again for
    /// the same schedule run and channel gives the same delivery.
    /// </summary>
    Task<DeliveryRef> DeliverScheduledAsync(ScheduledDeliveryRequest request, CancellationToken ct);
}

/// <param name="Channel"><c>email</c> or <c>whatsapp</c>.</param>
/// <param name="Recipient"><c>self</c>, or a contact id in R1.</param>
/// <param name="Format">Null for the default of the channel.</param>
/// <param name="ResultRef"><c>last</c> or a result handle.</param>
public sealed record DeliveryRequest(string Channel, string Recipient, FileFormat? Format, string ResultRef);

/// <param name="Card">The event for the app.</param>
/// <param name="FileId">The file that will be sent.</param>
public sealed record DeliveryProposal(ConfirmationPart Card, string FileId);

/// <param name="ConfirmationId">The card.</param>
/// <param name="Status"><c>approved</c> or <c>rejected</c>.</param>
/// <param name="DeliveryId">For an approval.</param>
/// <param name="DeliveryStatus">For an approval: <c>Queued</c>, or <c>Cancelled</c> when a check failed.</param>
/// <param name="Reason">Why it was cancelled, for example <c>CONTACT_INACTIVE</c>.</param>
/// <param name="Message">Plain text for the user.</param>
public sealed record ConfirmationDecision(
    string ConfirmationId, string Status, Guid? DeliveryId, DeliveryStatus? DeliveryStatus, string? Reason, string Message);

/// <param name="TenantId">Tenant of the schedule.</param>
/// <param name="UserId">Owner of the schedule.</param>
/// <param name="ScheduleId">The schedule.</param>
/// <param name="ScheduleRunId">The occurrence; with the channel the key that makes a second call harmless.</param>
/// <param name="Channel"><c>email</c> or <c>whatsapp</c>.</param>
/// <param name="ContactId">The verified contact of the owner.</param>
/// <param name="FileId">The file E11 has made; null when there was no data.</param>
/// <param name="Content">What the message says.</param>
/// <param name="Language">Stored language of the schedule.</param>
public sealed record ScheduledDeliveryRequest(
    Guid TenantId, string UserId, Guid ScheduleId, Guid ScheduleRunId, string Channel, Guid ContactId, string? FileId, DeliveryContent Content, ReplyLanguage Language)
{
    /// <summary>Thread of the schedule, for notices.</summary>
    public string? RunId { get; init; }
}

/// <param name="DeliveryId">The delivery.</param>
/// <param name="Status">Its state right after the call.</param>
/// <param name="Reason">Why it was cancelled.</param>
public sealed record DeliveryRef(Guid DeliveryId, DeliveryStatus Status, string? Reason);

/// <summary>What a message says about its file; written when the card is made, so that a retry sends the same text.</summary>
/// <param name="Title">Title of the report.</param>
/// <param name="Interpretation">How the question was understood.</param>
/// <param name="Tier">1, 2 or 3.</param>
/// <param name="Rows">Rows of the file.</param>
/// <param name="Period">For example <c>01-Nov-2026 to 30-Nov-2026</c>.</param>
/// <param name="Company">Display name of the tenant.</param>
/// <param name="Narrative">The checked text of the answer; schedules have none.</param>
/// <param name="Preview">The first rows for the body of an email, personal data masked; null without rows.</param>
public sealed record DeliveryContent(
    string Title, string? Interpretation, int Tier, long Rows, string? Period, string Company, string? Narrative, Exports.ReportPreview? Preview = null);

/// <summary>A tool error of <c>propose_delivery</c>, one of <see cref="DeliveryErrors"/>.</summary>
public sealed class DeliveryException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;

    /// <summary>Whether another call in the same run makes sense.</summary>
    public bool Retryable { get; init; }
}

/// <summary>A decision that is not possible any more: 400 VALIDATION_FAILED.</summary>
public sealed class ConfirmationException(string message) : Exception(message);

/// <summary>Takes the email channel off a schedule after a one-click unsubscribe (UC-DLV-05). E11 implements it.</summary>
public interface IScheduleUnsubscriber
{
    /// <returns>False when nothing was changed: unknown or already stopped.</returns>
    Task<bool> UnsubscribeEmailAsync(Guid tenantId, Guid scheduleId, Guid contactId, CancellationToken ct);

    /// <summary>A WhatsApp STOP: every WhatsApp schedule of the contact is stopped (E11 §3.5).</summary>
    /// <returns>The number of schedules stopped.</returns>
    Task<int> StopWhatsAppAsync(Guid tenantId, Guid contactId, CancellationToken ct) => Task.FromResult(0);
}

/// <summary>Email rules of E10 §4.4 that need no service.</summary>
public static class EmailRules
{
    public const long AttachMaxBytes = 5_242_880;

    /// <summary>Rows of the result that the body of an email shows; the file has them all.</summary>
    public const int PreviewRows = 10;

    /// <summary>Columns that fit the body of an email on a phone.</summary>
    public const int PreviewColumns = 6;

    public const string Attachment = "attachment";
    public const string Link = "link";

    /// <summary>
    /// <c>attachment</c> up to the limit, else <c>link</c>; null for a file with personal data above it, which may not
    /// leave by email at all (BR-DLV-E10-44, [DR-0132]).
    /// </summary>
    public static string? ModeOf(long sizeBytes, bool containsPii, long maxBytes = AttachMaxBytes) =>
        sizeBytes <= maxBytes ? Attachment : containsPii ? null : Link;

    /// <summary><c>title: period</c>, with <c>[Unverified] </c> for Tier 3, at most 120 characters (BR-DLV-E10-42).</summary>
    public static string SubjectOf(string title, string? period, bool unverified)
    {
        var subject = (unverified ? "[Unverified] " : "") + (period is { Length: > 0 } ? $"{title}: {period}" : title);
        subject = string.Join(' ', subject.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return Text.SafeText.Cut(subject, 120);
    }
}

/// <summary>Whether a failed send is tried again (BR-DLV-E10-60, -61).</summary>
public enum SendFailure
{
    Transient,
    Permanent,

    /// <summary>Permanent, and the template is paused as well (FR-DLV-014).</summary>
    Template,
}

/// <summary>Sorts provider errors into transient and permanent ones.</summary>
public static class ProviderErrors
{
    private static readonly HashSet<string> SesTransient = new(StringComparer.Ordinal) { "TooManyRequestsException", "ThrottlingException", "LimitExceededException" };

    /// <summary>SES v2: throttling and 5xx are transient, every other rejection is permanent.</summary>
    public static SendFailure Ses(string? errorCode, int? httpStatus) =>
        errorCode is not null && SesTransient.Contains(errorCode) ? SendFailure.Transient
        : httpStatus is >= 500 or 429 ? SendFailure.Transient
        : httpStatus is null && errorCode is null ? SendFailure.Transient // no answer: network
        : SendFailure.Permanent;

    /// <summary>SMTP reply codes: 4xx transient, 5xx permanent. No reply at all is a network error.</summary>
    public static SendFailure Smtp(int? replyCode) => replyCode is >= 500 and < 600 ? SendFailure.Permanent : SendFailure.Transient;

    /// <summary>HTTP: 429, 5xx, timeouts and DNS errors (no status) are transient; other 4xx are permanent.</summary>
    public static SendFailure Http(int? status) => status is null or 429 or >= 500 ? SendFailure.Transient : SendFailure.Permanent;

    /// <summary>The Graph API: the code lists of <c>config/whatsapp-errors.yaml</c> first, then the HTTP status.</summary>
    public static SendFailure WhatsApp(int? code, int? httpStatus, WhatsAppErrorCodes codes)
    {
        ArgumentNullException.ThrowIfNull(codes);
        return code is { } known && codes.Transient.Contains(known) ? SendFailure.Transient
            : code is { } template && codes.Template.Contains(template) ? SendFailure.Template
            : code is { } permanent && codes.Permanent.Contains(permanent) ? SendFailure.Permanent
            : Http(httpStatus);
    }
}

/// <summary>The lists of <c>config/whatsapp-errors.yaml</c>.</summary>
public sealed record WhatsAppErrorCodes(IReadOnlySet<int> Transient, IReadOnlySet<int> Permanent, IReadOnlySet<int> Template);

/// <summary>The endpoints of Meta: <c>GET</c> and <c>POST /webhooks/whatsapp</c> (UC-DLV-03).</summary>
public interface IWhatsAppWebhook
{
    /// <summary>The challenge to echo, or null for a wrong token or mode (then 403).</summary>
    string? Verify(string? mode, string? verifyToken, string? challenge);

    /// <summary>HMAC-SHA256 of the raw body with the app secret, compared in constant time (FR-DLV-012).</summary>
    bool IsSigned(ReadOnlySpan<byte> body, string? signatureHeader);

    /// <summary>Handles a signed body. Events seen before are skipped.</summary>
    /// <exception cref="WebhookTooEarlyException">An event to handle later: 500 so that Meta sends it again, but no refusal.</exception>
    /// <exception cref="Exception">Anything: the endpoint answers 500 so that Meta sends it again.</exception>
    Task ProcessAsync(ReadOnlyMemory<byte> body, CancellationToken ct);

    /// <summary>Counts and logs a refused webhook (<c>webhook.rejected</c>).</summary>
    void Rejected(string reason);
}

/// <summary>
/// A status came before the message id of its send was saved; the receipt is forgotten and Meta sends it again (UC-DLV-03 E3).
/// </summary>
public sealed class WebhookTooEarlyException(string message) : Exception(message);

/// <summary>Links without a login: <c>/f/{token}</c> and <c>/u/{token}</c>.</summary>
public interface IDeliveryLinks
{
    /// <summary>
    /// The file of a valid link; null for anything else (one 404 for all). Every token costs one signature check and one
    /// lookup, so the time does not tell which check failed (BR-EXP-E09-37).
    /// </summary>
    /// <param name="token">The token of the path.</param>
    /// <param name="clientNetwork">The network of the client, such as <c>203.0.113.0/24</c>, for the audit.</param>
    /// <param name="ct">Cancels the call.</param>
    Task<Exports.FileDownload?> OpenFileAsync(string token, string? clientNetwork, CancellationToken ct);

    /// <summary>The page of <c>GET /u/{token}</c>: one button that posts to the same address. Changes nothing.</summary>
    string UnsubscribePage(string action, bool done);

    /// <summary>The one-click unsubscribe (RFC 8058). Silent for an invalid token or a stopped schedule.</summary>
    Task UnsubscribeAsync(string token, CancellationToken ct);
}
