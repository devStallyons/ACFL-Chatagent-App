using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using Colorfly.Agent.Core.Language;
using Colorfly.Agent.Core.Text;

namespace Colorfly.Agent.Core.Delivery;

/// <summary>Whether a WhatsApp contact may get messages (BR-DLV-E10-10).</summary>
public static class OptIn
{
    /// <summary>
    /// True when an opt-in is recorded, no opt-out came after it, and no global STOP of the number is newer than it.
    /// </summary>
    public static bool IsValid(DateTimeOffset? optInAt, DateTimeOffset? optOutAt, DateTimeOffset? suppressedAt) =>
        optInAt is { } optIn && (optOutAt is null || optOutAt < optIn) && (suppressedAt is null || suppressedAt < optIn);
}

/// <summary>STOP words and the quick-reply payload of <c>config/whatsapp-stop-keywords.yaml</c> (BR-DLV-E10-11).</summary>
public sealed class StopKeywords
{
    private readonly HashSet<string> keywords;
    private readonly HashSet<string> payloads;

    public StopKeywords(IEnumerable<string> keywords, IEnumerable<string> payloads)
    {
        ArgumentNullException.ThrowIfNull(keywords);
        ArgumentNullException.ThrowIfNull(payloads);
        this.keywords = [.. keywords.Select(Clean).Where(word => word.Length > 0)];
        this.payloads = [.. payloads.Select(payload => payload.Trim()).Where(payload => payload.Length > 0)];
    }

    /// <summary>Exact match after trimming, NFC and case folding; a payload must be the same.</summary>
    public bool IsStop(string? text, string? payload) =>
        (payload is not null && payloads.Contains(payload.Trim())) || (text is not null && keywords.Contains(Clean(text)));

    private static string Clean(string text) => SafeText.Normalize(text.Trim()).ToUpperInvariant();
}

/// <summary>A WhatsApp template by name and language.</summary>
/// <param name="Name">For example <c>report_document_v1</c>.</param>
/// <param name="Language"><c>en</c> or <c>hi</c>.</param>
/// <param name="HasDocument">With a DOCUMENT header.</param>
public sealed record TemplateChoice(string Name, string Language, bool HasDocument);

/// <summary>The four templates of E10 §4.3 and how one is chosen (BR-DLV-E10-21).</summary>
public static class Templates
{
    public const string Document = "report_document_v1";
    public const string Unverified = "report_document_unverified_v1";
    public const string Link = "report_link_v1";
    public const string NoData = "report_no_data_v1";

    public static IReadOnlyList<string> All { get; } = [Document, Unverified, Link, NoData];

    /// <param name="tier">Tier of the result; 3 is generated SQL.</param>
    /// <param name="linkMode">The tenant sends links (<c>whatsappMode = link</c>).</param>
    /// <param name="noData">A scheduled run without data.</param>
    /// <param name="language">Language of the confirming run or of the schedule.</param>
    public static TemplateChoice Select(int? tier, bool linkMode, bool noData, ReplyLanguage language)
    {
        var code = language == ReplyLanguage.Hindi ? "hi" : "en";
        return noData ? new(NoData, code, false)
            : tier == 3 ? new(Unverified, code, true)
            : linkMode ? new(Link, code, false)
            : new(Document, code, true);
    }

    /// <summary>
    /// A text for a body variable: NFC, control characters as spaces, single spaces, cut on a character boundary to the
    /// limit and never empty (BR-DLV-E10-20).
    /// </summary>
    public static string Variable(string? value, int max)
    {
        var text = new StringBuilder();
        var space = false;
        foreach (var rune in SafeText.Normalize(value ?? "").EnumerateRunes())
        {
            var blank = Rune.IsControl(rune) || Rune.IsWhiteSpace(rune);
            if (blank)
            {
                space = text.Length > 0;
                continue;
            }

            if (space)
            {
                text.Append(' ');
                space = false;
            }

            text.Append(rune.ToString());
        }

        var clean = text.ToString();
        var starts = CharacterStarts(clean);
        if (starts.Count > max)
        {
            clean = clean[..starts[max]].TrimEnd();
        }

        return clean.Length == 0 ? "-" : clean;
    }

    /// <summary>
    /// Where each character as a reader sees it starts. A virama joins the next consonant into one conjunct (क्ष), which
    /// the text elements of .NET split.
    /// </summary>
    private static List<int> CharacterStarts(string text)
    {
        var starts = new List<int>();
        var joins = false;
        foreach (var start in StringInfo.ParseCombiningCharacters(text))
        {
            if (!joins)
            {
                starts.Add(start);
            }

            var end = start + StringInfo.GetNextTextElementLength(text, start) - 1;
            joins = text[end] is '\u094D' or '\u09CD' or '\u0A4D' or '\u0ACD' or '\u0B4D' or '\u0BCD' or '\u0C4D' or '\u0CCD' or '\u0D4D';
        }

        return starts;
    }
}

/// <summary>States of a delivery (E10 §8).</summary>
public enum DeliveryStatus
{
    Queued,
    Sending,
    RetryScheduled,
    Sent,
    Delivered,
    Read,
    Failed,
    Cancelled,
}

public static class DeliveryStatuses
{
    /// <summary>
    /// The status names of the SRS for API and audit (BR-DLV-E10-51): <c>queued</c>, <c>sent</c>, <c>delivered</c>,
    /// <c>read</c>, <c>failed</c>.
    /// </summary>
    public static string ExternalOf(DeliveryStatus status) => status switch
    {
        DeliveryStatus.Queued or DeliveryStatus.RetryScheduled => "queued",
        DeliveryStatus.Sending or DeliveryStatus.Sent => "sent",
        DeliveryStatus.Delivered => "delivered",
        DeliveryStatus.Read => "read",
        DeliveryStatus.Failed or DeliveryStatus.Cancelled => "failed",
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, null),
    };

    /// <summary>Order of the states a webhook may move to; a lower one never replaces a higher one (BR-DLV-E10-50).</summary>
    public static int RankOf(DeliveryStatus status) => status switch
    {
        DeliveryStatus.Sent => 1,
        DeliveryStatus.Delivered => 2,
        DeliveryStatus.Read => 3,
        _ => 0,
    };
}

/// <summary>Tool errors of <c>propose_delivery</c> and reasons of a cancelled delivery (E10 §3.1, §8).</summary>
public static class DeliveryErrors
{
    public const string RecipientNotAllowed = "RECIPIENT_NOT_ALLOWED";
    public const string ContactNotVerified = "CONTACT_NOT_VERIFIED";
    public const string NotOptedIn = "WHATSAPP_NOT_OPTED_IN";
    public const string ChannelUnavailable = "CHANNEL_UNAVAILABLE";
    public const string TooLargeForEmail = "FILE_TOO_LARGE_FOR_EMAIL";
    public const string LimitReached = "DELIVERY_LIMIT_REACHED";

    public const string ContactInactive = "CONTACT_INACTIVE";
    public const string FileExpired = "FILE_EXPIRED";
    public const string TenantDisabled = "TENANT_DISABLED";
    public const string OptedOut = "OPTED_OUT";
    public const string TemplatePaused = "TEMPLATE_PAUSED";
    public const string DailyUniqueLimit = "DAILY_UNIQUE_LIMIT";
}

/// <summary>Ids of contacts as the outside sees them: <c>ct_</c> and 26 small letters and digits of base32 [DR-0070].</summary>
public static class ContactRefs
{
    private const string Alphabet = "0123456789abcdefghjkmnpqrstvwxyz";

    public static string Of(Guid contactId)
    {
        Span<byte> bytes = stackalloc byte[16];
        contactId.TryWriteBytes(bytes, bigEndian: true, out _);
        var value = BinaryPrimitives.ReadUInt128BigEndian(bytes);
        Span<char> chars = stackalloc char[26];
        for (var i = chars.Length - 1; i >= 0; i--)
        {
            chars[i] = Alphabet[(int)(value & 31)];
            value >>= 5;
        }

        return "ct_" + new string(chars);
    }

    public static bool TryParse(string? reference, out Guid contactId)
    {
        contactId = Guid.Empty;
        if (reference is not { Length: 29 } || !reference.StartsWith("ct_", StringComparison.Ordinal) || reference[3] > '7')
        {
            return false; // 26 characters carry 130 bits; the first one holds only three of the 128
        }

        UInt128 value = 0;
        foreach (var c in reference.AsSpan(3))
        {
            var digit = Alphabet.IndexOf(c, StringComparison.Ordinal);
            if (digit < 0)
            {
                return false;
            }

            value = (value << 5) | (uint)digit;
        }

        Span<byte> bytes = stackalloc byte[16];
        BinaryPrimitives.WriteUInt128BigEndian(bytes, value);
        contactId = new Guid(bytes, bigEndian: true);
        return true;
    }
}
