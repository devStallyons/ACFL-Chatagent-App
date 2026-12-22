using System.Globalization;
using Colorfly.Agent.Core.Runs;

namespace Colorfly.Agent.Core.Privacy;

/// <summary>
/// Masks personal data for display (E15 FR-SEC-005, BR-SEC-E15-07, DR-0154): tables, charts, files, email bodies and
/// WhatsApp captions show the masked form unless the tenant role policy grants <c>piiUnmasked</c> to the role of the
/// caller, which only <c>ADMIN</c> can have (BR-SEC-E15-08, DR-0233).
/// </summary>
public static class PiiMasker
{
    /// <summary>The form of an address, of <c>other</c> and of a token that is not in the map.</summary>
    public const string Masked = "[masked]";

    private const string Stars = "***";
    private const string PhoneStars = "******";
    private const string GovIdMask = "XXXX";

    /// <summary>
    /// Whether the caller sees personal data unmasked: the role policy of the tenant in force now (it follows the registry
    /// generation, so a change reaches runs and pages within 60 s).
    /// </summary>
    public static bool SeesPii(TenantUserContext caller)
    {
        ArgumentNullException.ThrowIfNull(caller);
        return caller.Tenant.Settings.RolePolicy.IsPiiUnmasked(caller.Role);
    }

    /// <summary>The masked form of a value (BR-SEC-E15-07). Null and empty text stay as they are.</summary>
    public static string? MaskValue(PiiKind kind, string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return value;
        }

        return kind switch
        {
            PiiKind.Phone => Phone(value),
            PiiKind.Email => Email(value),
            PiiKind.Name => Name(value),
            PiiKind.GovId => GovId(value),
            _ => Masked,
        };
    }

    /// <summary>A value of a result in its masked form: text, also for a number or date of a personal-data column.</summary>
    public static object? Mask(PiiKind kind, object? value) => value switch
    {
        null => null,
        string text => MaskValue(kind, text),
        DateOnly day => MaskValue(kind, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
        _ => MaskValue(kind, Convert.ToString(value, CultureInfo.InvariantCulture)),
    };

    // ******3210; +91******1234 keeps the plus and the country code. Fewer than 4 digits: all masked (DR-0204).
    private static string Phone(string value)
    {
        var digits = string.Concat(value.Where(char.IsAsciiDigit));
        if (digits.Length < 4)
        {
            return PhoneStars;
        }

        var country = value.TrimStart().StartsWith('+') && digits.Length > 10 ? "+" + digits[..^10] : "";
        return country + PhoneStars + digits[^4..];
    }

    // r***@example.test
    private static string Email(string value)
    {
        var at = value.LastIndexOf('@');
        return at < 1 || at == value.Length - 1 ? Masked : FirstLetter(value.Trim()) + Stars + value[at..].Trim();
    }

    // R*** K*** S***
    private static string Name(string value)
    {
        var words = value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return words.Length == 0 ? Masked : string.Join(' ', words.Select(word => FirstLetter(word) + Stars));
    }

    // XXXX9012: the last 4 letters or digits.
    private static string GovId(string value)
    {
        var characters = value.Where(char.IsAsciiLetterOrDigit).ToArray();
        return characters.Length < 4 ? GovIdMask : GovIdMask + new string(characters[^4..]).ToUpperInvariant();
    }

    // One letter, also one that takes two UTF-16 units or has a combining mark.
    private static string FirstLetter(string word) => word[..StringInfo.GetNextTextElementLength(word)];
}
