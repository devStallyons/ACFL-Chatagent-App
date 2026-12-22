using System.Security.Cryptography;
using System.Text;
using Colorfly.Agent.Core.Tenancy;

namespace Colorfly.Agent.Infrastructure.Tenancy;

/// <summary>
/// Checks a presented secret against the current and the previous hash. Every call computes two HMACs over 46 bytes and
/// compares both in constant time, whatever is missing or malformed.
/// </summary>
internal sealed class SecretVerifier(SecretHasher hasher, TimeProvider time) : ISecretVerifier
{
    // Take the place of a missing hash or pepper. A match against them never counts.
    private readonly byte[] noHmac = RandomNumberGenerator.GetBytes(HMACSHA256.HashSizeInBytes);
    private readonly byte[] noPepper = RandomNumberGenerator.GetBytes(32);

    public SecretCheckResult Verify(ReadOnlySpan<char> presentedSecret, TenantEntry? entry)
    {
        Span<byte> secret = stackalloc byte[TenantSecret.Length];
        secret.Fill((byte)'x');
        var wellFormed = TenantSecret.IsValid(presentedSecret);
        if (wellFormed)
        {
            Encoding.ASCII.GetBytes(presentedSecret, secret);
        }

        var current = Matches(secret, entry?.CurrentSecret);
        var previous = Matches(secret, entry?.PreviousSecret);
        var inGrace = time.GetUtcNow() < (entry?.PreviousValidUntil ?? DateTimeOffset.MinValue);
        CryptographicOperations.ZeroMemory(secret);

        return (wellFormed, current, previous && inGrace) switch
        {
            (true, true, _) => SecretCheckResult.Current,
            (true, _, true) => SecretCheckResult.Previous,
            _ => SecretCheckResult.None,
        };
    }

    private bool Matches(ReadOnlySpan<byte> secret, TenantSecretHash? stored)
    {
        var pepperKnown = hasher.TryGetPepper(stored?.PepperVersion ?? hasher.CurrentVersion, out var pepper);
        Span<byte> hmac = stackalloc byte[HMACSHA256.HashSizeInBytes];
        HMACSHA256.HashData(pepper ?? noPepper, secret, hmac);
        return CryptographicOperations.FixedTimeEquals(hmac, stored?.Hmac ?? noHmac) & stored is not null & pepperKnown;
    }
}
