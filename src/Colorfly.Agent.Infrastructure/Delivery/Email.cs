using System.Globalization;
using System.Net.Sockets;
using Amazon;
using Amazon.Runtime;
using Amazon.SimpleEmailV2;
using Amazon.SimpleEmailV2.Model;
using Colorfly.Agent.Core.Delivery;
using Colorfly.Agent.Core.Exports;
using Colorfly.Agent.Core.Language;
using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.Options;
using MimeKit;

namespace Colorfly.Agent.Infrastructure.Delivery;

/// <summary>What a provider said to one send.</summary>
/// <param name="ProviderMsgId">SES message id, SMTP Message-ID, or the wamid.</param>
/// <param name="Failure">Null when it was accepted.</param>
/// <param name="ErrorCode">Code of the provider, for <c>last_error_code</c>.</param>
/// <param name="ErrorMessage">Masked text, at most 500 characters.</param>
/// <param name="Ambiguous">The request may have arrived: no answer after it was sent (BR-DLV-E10-63).</param>
internal sealed record ProviderResult(string? ProviderMsgId, SendFailure? Failure, string? ErrorCode, string? ErrorMessage, bool Ambiguous = false)
{
    public static ProviderResult Accepted(string id) => new(id, null, null, null);

    public static ProviderResult Failed(SendFailure failure, string? code, string? message, bool ambiguous = false) =>
        new(null, failure, code, SafeError.Of(message), ambiguous);
}

/// <summary>Sends one MIME message (IR-006). The same message for SES and SMTP.</summary>
internal interface IEmailSender
{
    /// <summary><c>ses</c> or <c>smtp</c>, for the delivery row.</summary>
    string Provider { get; }

    Task<ProviderResult> SendAsync(MimeMessage message, CancellationToken ct);
}

/// <summary>SMTP through MailKit: Mailpit in development (no TLS, no login), or the SMTP server of the client.</summary>
internal sealed class SmtpEmailSender(IOptions<EmailOptions> options) : IEmailSender
{
    public string Provider => "smtp";

    public async Task<ProviderResult> SendAsync(MimeMessage message, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(message);
        var smtp = options.Value.Smtp;
        using var client = new SmtpClient { Timeout = smtp.TimeoutSeconds * 1_000 };
        var sending = false;
        try
        {
            await client.ConnectAsync(smtp.Host, smtp.Port, Enum.Parse<SecureSocketOptions>(smtp.Security), ct);
            if (!string.IsNullOrEmpty(smtp.User))
            {
                await client.AuthenticateAsync(smtp.User, smtp.Password ?? "", ct);
            }

            sending = true;
            await client.SendAsync(message, ct);
        }
        catch (SmtpCommandException ex)
        {
            return ProviderResult.Failed(ProviderErrors.Smtp((int)ex.StatusCode), ((int)ex.StatusCode).ToString(CultureInfo.InvariantCulture), ex.Message);
        }
        catch (AuthenticationException ex)
        {
            return ProviderResult.Failed(SendFailure.Permanent, "SMTP_AUTH", ex.Message);
        }
        catch (Exception ex) when (ex is SmtpProtocolException or IOException or SocketException or TimeoutException or ServiceNotConnectedException
            || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return ProviderResult.Failed(SendFailure.Transient, "SMTP_NETWORK", ex.Message, ambiguous: sending);
        }

        // The 250 after DATA is the acceptance. A QUIT that fails or gets no answer after it must not send the message twice.
        try
        {
            await client.DisconnectAsync(quit: true, CancellationToken.None);
        }
        catch (Exception ex) when (ex is SmtpProtocolException or SmtpCommandException or IOException or SocketException or TimeoutException
            or ServiceNotConnectedException or OperationCanceledException)
        {
            // The server has the message; the connection is closed when the client is disposed.
        }

        return ProviderResult.Accepted(message.MessageId ?? "");
    }
}

/// <summary>SES v2 <c>SendEmail</c> with the raw MIME message in <c>ap-south-1</c> [DR-0036]. Credentials from the AWS chain.</summary>
internal sealed class SesEmailSender(IOptions<EmailOptions> options) : IEmailSender, IDisposable
{
    private readonly Lazy<AmazonSimpleEmailServiceV2Client> client = new(() =>
    {
        var ses = options.Value.Ses;
        var config = new AmazonSimpleEmailServiceV2Config { Timeout = TimeSpan.FromSeconds(30), MaxErrorRetry = 0 };
        if (ses.ServiceUrl is { Length: > 0 } url)
        {
            config.ServiceURL = url;
            config.AuthenticationRegion = ses.Region;
        }
        else
        {
            config.RegionEndpoint = RegionEndpoint.GetBySystemName(ses.Region);
        }

        return new AmazonSimpleEmailServiceV2Client(config);
    });

    public string Provider => "ses";

    public async Task<ProviderResult> SendAsync(MimeMessage message, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(message);
        using var raw = new MemoryStream();
        await message.WriteToAsync(raw, ct);
        raw.Position = 0;
        var request = new SendEmailRequest
        {
            FromEmailAddress = options.Value.From,
            Destination = new() { ToAddresses = [.. message.To.Mailboxes.Select(mailbox => mailbox.Address)] },
            Content = new() { Raw = new() { Data = raw } },
            ConfigurationSetName = options.Value.Ses.ConfigurationSet,
        };
        try
        {
            var response = await client.Value.SendEmailAsync(request, ct);
            return ProviderResult.Accepted(response.MessageId);
        }
        catch (AmazonServiceException ex)
        {
            return ProviderResult.Failed(ProviderErrors.Ses(ex.ErrorCode, (int)ex.StatusCode), ex.ErrorCode, ex.Message);
        }
        catch (Exception ex) when (ex is AmazonClientException or HttpRequestException or IOException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return ProviderResult.Failed(SendFailure.Transient, "SES_NETWORK", ex.Message, ambiguous: ex is OperationCanceledException);
        }
    }

    public void Dispose()
    {
        if (client.IsValueCreated)
        {
            client.Value.Dispose();
        }
    }
}

/// <summary>What an email carries besides its text.</summary>
/// <param name="To">The decrypted address; only here and in the message.</param>
/// <param name="FileName">Name of the attachment or the linked file.</param>
/// <param name="Attachment">The bytes when the file is attached.</param>
/// <param name="Mime">Content type of the file.</param>
/// <param name="LinkUrl">The signed link when the file is too large.</param>
/// <param name="LinkExpires">End of the link.</param>
/// <param name="UnsubscribeUrl">For scheduled emails only.</param>
internal sealed record EmailParts(
    string To, string? FileName, byte[]? Attachment, string? Mime, string? LinkUrl, DateTimeOffset? LinkExpires, string? UnsubscribeUrl);

/// <summary>Builds the MIME message of a delivery (BR-DLV-E10-40 to 47). A retry builds the same Message-ID.</summary>
internal sealed class MimeBuilder(DeliveryData data, IOptions<EmailOptions> options)
{
    private static readonly TimeSpan India = TimeSpan.FromMinutes(330);
    private static readonly CultureInfo IndianEnglish = CultureInfo.GetCultureInfo("en-IN");

    public MimeMessage Build(Guid deliveryId, DeliveryContent content, ReplyLanguage language, EmailParts parts, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(parts);
        var email = options.Value;
        var message = new MimeMessage
        {
            MessageId = $"{deliveryId:D}@{email.FromDomain}",
            Subject = EmailRules.SubjectOf(content.Title, content.Period, content.Tier == 3),
            Date = now,
        };
        message.From.Add(new MailboxAddress(email.FromName, email.From));
        message.To.Add(MailboxAddress.Parse(parts.To));
        message.Headers.Add("X-Colorfly-Ref", deliveryId.ToString("D"));
        if (parts.UnsubscribeUrl is { } unsubscribe)
        {
            message.Headers.Add("List-Unsubscribe", $"<{unsubscribe}>");
            message.Headers.Add("List-Unsubscribe-Post", "List-Unsubscribe=One-Click");
        }

        var values = ValuesOf(content, language, parts, now);
        var body = new BodyBuilder
        {
            TextBody = MiniTemplate.Render(data.EmailTemplate(language, "txt"), values, html: false),
            HtmlBody = MiniTemplate.Render(data.EmailTemplate(language, "html"), values, html: true),
        };
        if (parts.Attachment is { } bytes)
        {
            body.Attachments.Add(parts.FileName ?? "report", bytes, ContentType.Parse(parts.Mime ?? "application/octet-stream"));
        }

        message.Body = body.ToMessageBody();
        return message;
    }

    private Dictionary<string, string?> ValuesOf(DeliveryContent content, ReplyLanguage language, EmailParts parts, DateTimeOffset now)
    {
        var rows = content.Rows.ToString("N0", IndianEnglish);
        var link = parts.LinkUrl is null ? null : data.Text(language, "email_link", ("url", parts.LinkUrl), ("date", Date(parts.LinkExpires!.Value)));
        var preview = content.Preview is { Rows.Count: > 0 } shown ? shown : null;
        return new()
        {
            ["brand"] = data.Text(language, "email_brand"),
            ["company"] = content.Company,
            ["title"] = content.Title,
            ["interpretation"] = content.Interpretation,
            ["tierLabel"] = data.Text(language, $"tier_{Math.Clamp(content.Tier, 1, 3)}"),
            ["verified"] = content.Tier == 3 ? null : "1",
            ["unverified"] = content.Tier == 3 ? "1" : null,
            ["rows"] = data.Text(language, "email_rows", ("rows", rows)),
            ["period"] = content.Period,
            ["narrative"] = content.Narrative,
            ["narrativeHtml"] = content.Narrative is { Length: > 0 } narrative ? EmailTable.Lines(narrative) : null,
            ["table"] = preview is null ? null : EmailTable.Html(preview),
            ["tableText"] = preview is null ? null : EmailTable.Text(preview),
            ["shownLine"] = preview is null ? null : ShownLine(preview, content.Rows, language),
            ["linkButton"] = parts.LinkUrl is null ? null : data.Text(language, "email_link_button"),
            ["linkUntil"] = parts.LinkUrl is null ? null : data.Text(language, "email_link_until", ("date", Date(parts.LinkExpires!.Value))),
            ["chart"] = null, // charts as PNG come with E09 in the MVP
            ["generated"] = data.Text(language, "email_generated", ("time", (now.ToOffset(India)).ToString("dd-MMM-yyyy HH:mm", CultureInfo.InvariantCulture))),
            ["attached"] = parts.Attachment is null ? null : data.Text(language, "email_attached", ("file", parts.FileName ?? "")),
            ["linkUrl"] = parts.LinkUrl,
            ["linkText"] = link,
            ["linkLine"] = link,
            ["footer"] = data.Text(language, "email_footer"),
            ["unsubscribeUrl"] = parts.UnsubscribeUrl,
            ["unsubscribeText"] = parts.UnsubscribeUrl is null ? null : data.Text(language, "email_unsubscribe", ("url", "")).TrimEnd(' ', ':'),
            ["unsubscribeLine"] = parts.UnsubscribeUrl is null ? null : data.Text(language, "email_unsubscribe", ("url", parts.UnsubscribeUrl)),
        };
    }

    /// <summary>How many rows the body shows of how many, and the columns only the file has; null when it shows all.</summary>
    private string? ShownLine(ReportPreview preview, long total, ReplyLanguage language)
    {
        var parts = new List<string>();
        if (preview.Rows.Count < total)
        {
            parts.Add(data.Text(
                language, "email_shown", ("shown", preview.Rows.Count.ToString("N0", IndianEnglish)), ("rows", total.ToString("N0", IndianEnglish))));
        }

        if (preview.HiddenColumns > 0)
        {
            parts.Add(preview.HiddenColumns == 1
                ? data.Text(language, "email_more_column")
                : data.Text(language, "email_more_columns", ("columns", preview.HiddenColumns.ToString("N0", IndianEnglish))));
        }

        return parts.Count == 0 ? null : string.Join(" ", parts);
    }

    public static string Date(DateTimeOffset time) => time.ToOffset(India).ToString("dd-MMM-yyyy", CultureInfo.InvariantCulture);
}
