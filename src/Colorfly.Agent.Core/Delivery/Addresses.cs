using System.Globalization;
using System.Text;

namespace Colorfly.Agent.Core.Delivery;

/// <summary>The two channels of a delivery (E10).</summary>
public static class Channels
{
    public const string Email = "email";

    public const string WhatsApp = "whatsapp";

    public static bool IsKnown(string? channel) => channel is Email or WhatsApp;
}

/// <summary>
/// One form for an address and the masked form that logs, traces, audit, cards and notices show (BR-DLV-E10-08, -09,
/// DATA-006). The plain address exists only in the contact store, encrypted, and in the message that is sent.
/// </summary>
public static class Addresses
{
    private const int MaxEmail = 254;

    // ITU calling codes with one or two digits; all others have three.
    private static readonly HashSet<string> ShortCodes =
    [
        "1", "7", "20", "27", "30", "31", "32", "33", "34", "36", "39", "40", "41", "43", "44", "45", "46", "47", "48", "49",
        "51", "52", "53", "54", "55", "56", "57", "58", "60", "61", "62", "63", "64", "65", "66", "81", "82", "84", "86",
        "90", "91", "92", "93", "94", "95", "98",
    ];

    /// <summary>The form that is stored, hashed and sent: an email in lower case, a phone number in E.164; null when it is not one.</summary>
    public static string? Normalize(string channel, string? address) => channel switch
    {
        Channels.Email => NormalizeEmail(address),
        Channels.WhatsApp => NormalizePhone(address),
        _ => null,
    };

    /// <summary>Trimmed and in lower case; null for anything that is not one plain address.</summary>
    public static string? NormalizeEmail(string? address)
    {
        var email = address?.Trim().ToLowerInvariant();
        if (email is null or { Length: 0 or > MaxEmail } || email.Count(c => c == '@') != 1 || email.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c is ',' or ';' or '<' or '>' or '"'))
        {
            return null;
        }

        var at = email.IndexOf('@', StringComparison.Ordinal);
        var domain = email[(at + 1)..];
        return at > 0 && domain.Contains('.', StringComparison.Ordinal) && !domain.StartsWith('.') && !domain.EndsWith('.') && !domain.Contains("..", StringComparison.Ordinal)
            ? email
            : null;
    }

    /// <summary>
    /// E.164 with the plus sign. Spaces, hyphens, dots and brackets are dropped; <c>00</c> stands for the plus; a number of
    /// ten digits from 6 to 9, or 91 and those ten digits, is an Indian mobile number. Null for anything else.
    /// </summary>
    public static string? NormalizePhone(string? number)
    {
        if (number is null)
        {
            return null;
        }

        var text = new StringBuilder(number.Length);
        foreach (var c in number.Trim())
        {
            if (c is ' ' or '-' or '.' or '(' or ')')
            {
                continue;
            }

            if (c != '+' && !char.IsAsciiDigit(c))
            {
                return null;
            }

            text.Append(c);
        }

        var digits = text.ToString();
        if (digits.StartsWith("00", StringComparison.Ordinal))
        {
            digits = "+" + digits[2..];
        }

        if (!digits.StartsWith('+'))
        {
            digits = digits switch
            {
                { Length: 10 } when digits[0] is >= '6' and <= '9' => "+91" + digits,
                { Length: 12 } when digits.StartsWith("91", StringComparison.Ordinal) && digits[2] is >= '6' and <= '9' => "+" + digits,
                _ => "",
            };
        }

        return digits.Length is >= 9 and <= 16 && digits[1] != '0' && digits[1..].All(char.IsAsciiDigit) ? digits : null;
    }

    /// <summary>The masked form of an address of the channel; <c>***</c> for one that cannot be read.</summary>
    public static string Mask(string channel, string address) => channel == Channels.WhatsApp ? MaskPhone(address) : MaskEmail(address);

    /// <summary>
    /// <c>r***@d***.in</c>: the first letter of the local part, the first letter of the domain and its last label
    /// [DR-0188], in lower case.
    /// </summary>
    public static string MaskEmail(string address)
    {
        var email = NormalizeEmail(address);
        if (email is null)
        {
            return "***";
        }

        var at = email.IndexOf('@', StringComparison.Ordinal);
        var domain = email[(at + 1)..];
        return string.Create(CultureInfo.InvariantCulture, $"{email[0]}***@{domain[0]}***.{domain[(domain.LastIndexOf('.') + 1)..]}");
    }

    /// <summary><c>+91******1234</c>: the plus, the calling code, six stars and the last four digits.</summary>
    public static string MaskPhone(string number)
    {
        var phone = NormalizePhone(number);
        if (phone is null)
        {
            return "***";
        }

        var code = CallingCode(phone[1..]);
        return $"+{code}******{phone[^4..]}";
    }

    private static string CallingCode(string digits) =>
        ShortCodes.Contains(digits[..1]) ? digits[..1] : ShortCodes.Contains(digits[..2]) ? digits[..2] : digits[..3];
}

/// <summary>The states of a contact in E14 §8.2, as the admin CLI and API show them.</summary>
public static class ContactStates
{
    public const string Unverified = "Unverified";
    public const string Active = "Active";
    public const string OptedOut = "OptedOut";
    public const string Disabled = "Disabled";
    public const string Deleted = "Deleted";
}

/// <summary>A contact as the admin CLI and API show it: the address masked, the state of E14 §8.2.</summary>
/// <param name="ContactId">The opaque id <c>ct_…</c>.</param>
/// <param name="UserId">User code, as the app sends it.</param>
/// <param name="Channel"><c>email</c> or <c>whatsapp</c>.</param>
/// <param name="Address">Masked (BR-DLV-E10-08); the plain address is never shown.</param>
/// <param name="Status">One of <see cref="ContactStates"/>.</param>
/// <param name="VerifiedAt">When it was verified.</param>
/// <param name="OptInAt">When the WhatsApp consent was given.</param>
/// <param name="OptOutAt">When it was withdrawn.</param>
/// <param name="CreatedAt">When it was added.</param>
public sealed record ContactInfo(
    string ContactId, string UserId, string Channel, string Address, string Status, DateTimeOffset? VerifiedAt, DateTimeOffset? OptInAt,
    DateTimeOffset? OptOutAt, DateTimeOffset CreatedAt);

/// <summary>
/// The contacts of a tenant for the admin CLI and the admin API (E14 §3.8, §5.3). Both call the same implementation, so they
/// leave the same rows and audit events. Wrong input throws <see cref="Tenancy.TenantAdminException"/> (VALIDATION_FAILED with
/// the field); a method on one contact returns false, or null, when the tenant has no such contact or it is deleted.
/// </summary>
public interface IContactAdmin
{
    Task<ContactInfo> AddContactAsync(Guid tenantId, string userId, string channel, string address, string actor, CancellationToken ct);

    Task<IReadOnlyList<ContactInfo>> ListAsync(Guid tenantId, string? userId, CancellationToken ct);

    Task<ContactInfo?> FindAsync(Guid tenantId, Guid contactId, CancellationToken ct);

    Task<bool> VerifyAsync(Guid tenantId, Guid contactId, string method, string? evidence, string actor, CancellationToken ct);

    Task<bool> OptInAsync(Guid tenantId, Guid contactId, string source, string? wording, DateTimeOffset? at, string actor, CancellationToken ct);

    Task<bool> OptOutAsync(Guid tenantId, Guid contactId, string actor, CancellationToken ct);

    /// <summary>Disable, or enable again (then Unverified).</summary>
    Task<bool> SetStatusAsync(Guid tenantId, Guid contactId, bool active, string actor, CancellationToken ct);

    Task<bool> ChangeAddressAsync(Guid tenantId, Guid contactId, string address, string actor, CancellationToken ct);

    Task<bool> DeleteContactAsync(Guid tenantId, Guid contactId, string actor, CancellationToken ct);
}
