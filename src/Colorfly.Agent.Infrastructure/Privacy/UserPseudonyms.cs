using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;

namespace Colorfly.Agent.Infrastructure.Privacy;

/// <summary>Section <c>Colorfly:Privacy</c> (E15 §7.1).</summary>
public sealed class PrivacyOptions
{
    public const string Section = "Colorfly:Privacy";

    /// <summary>
    /// Base64 of at least 32 random bytes, from the secret store (E15 §7.2). Never rotated: another key gives other
    /// pseudonyms, and the erased users could no longer be told apart in the audit trail.
    /// </summary>
    public string? ErasureKey { get; set; }
}

/// <summary>
/// The pseudonym of an erased user (BR-SEC-E15-14): <c>erased:</c> + base64url(HMAC-SHA256(K_tenant, user_id))[0..22],
/// with K_tenant derived from the erasure key and the tenant id. The same user gets the same pseudonym in one tenant and
/// another one in every other tenant; without the key it cannot be turned back.
/// </summary>
internal sealed class UserPseudonyms(IOptions<PrivacyOptions> options)
{
    public const string Prefix = "erased:";
    private const int MinKeyBytes = 32;
    private const int Length = 22;

    private readonly Lazy<byte[]?> key = new(() => Decode(options.Value.ErasureKey));

    /// <summary>True when the key is set and long enough.</summary>
    public bool IsConfigured => key.Value is not null;

    /// <exception cref="OptionsValidationException">The key is missing or shorter than 32 bytes.</exception>
    public string Of(Guid tenantId, string userId)
    {
        ArgumentNullException.ThrowIfNull(userId);
        var master = key.Value ?? throw new OptionsValidationException(
            PrivacyOptions.Section,
            typeof(PrivacyOptions),
            [$"{PrivacyOptions.Section}:{nameof(PrivacyOptions.ErasureKey)} must be set to at least {MinKeyBytes} bytes in base64 before a user can be erased."]);
        var tenantKey = HKDF.DeriveKey(
            HashAlgorithmName.SHA256, master, 32, salt: tenantId.ToByteArray(), info: Encoding.ASCII.GetBytes("colorfly.privacy.erasure.v1"));
        var hash = HMACSHA256.HashData(tenantKey, Encoding.UTF8.GetBytes(userId));
        return Prefix + Base64Url.EncodeToString(hash)[..Length];
    }

    private static byte[]? Decode(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        try
        {
            var bytes = Convert.FromBase64String(value.Trim());
            return bytes.Length >= MinKeyBytes ? bytes : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }
}
