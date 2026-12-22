using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace Colorfly.Agent.Core.Tenancy;

/// <summary>The secret a client app presents (BR-TEN-E02-08): <c>sk_</c> and 256 random bits. Only its hash is stored.</summary>
public static partial class TenantSecret
{
    public const int Length = 46;

    public static SensitiveText New()
    {
        Span<byte> random = stackalloc byte[32];
        RandomNumberGenerator.Fill(random);
        var secret = "sk_" + Base64Url.EncodeToString(random);
        CryptographicOperations.ZeroMemory(random);
        return new(secret);
    }

    public static bool IsValid(ReadOnlySpan<char> value) => Pattern().IsMatch(value);

    [GeneratedRegex(@"^sk_[A-Za-z0-9_-]{43}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Pattern();
}
