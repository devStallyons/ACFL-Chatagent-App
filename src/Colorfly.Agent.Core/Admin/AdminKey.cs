using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Colorfly.Agent.Core.Tenancy;

namespace Colorfly.Agent.Core.Admin;

/// <summary>
/// An admin API key (BR-ADM-E14-02): <c>ak_</c>, a key id of 8 letters and digits, <c>_</c> and a secret of 256 random bits
/// in 43 base64url characters. Only an HMAC of the secret is stored; the key is shown once.
/// </summary>
public static partial class AdminKey
{
    private const string IdAlphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";

    /// <summary>A new key id and the whole key.</summary>
    public static (string KeyId, SensitiveText Key) New()
    {
        var keyId = RandomNumberGenerator.GetString(IdAlphabet, 8);
        Span<byte> random = stackalloc byte[32];
        RandomNumberGenerator.Fill(random);
        var key = $"ak_{keyId}_{Base64Url.EncodeToString(random)}";
        CryptographicOperations.ZeroMemory(random);
        return (keyId, new SensitiveText(key));
    }

    /// <summary>Splits a presented key. False when it does not have the form of a key.</summary>
    public static bool TryParse(string? key, out string keyId, out string secret)
    {
        (keyId, secret) = (string.Empty, string.Empty);
        if (key is null || !Pattern().IsMatch(key))
        {
            return false;
        }

        (keyId, secret) = (key[3..11], key[12..]);
        return true;
    }

    public static bool IsKeyId(string? keyId) => keyId is not null && IdPattern().IsMatch(keyId);

    [GeneratedRegex(@"^ak_[A-Za-z0-9]{8}_[A-Za-z0-9_-]{43}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Pattern();

    [GeneratedRegex(@"^[A-Za-z0-9]{8}\z", RegexOptions.CultureInvariant)]
    private static partial Regex IdPattern();
}

/// <summary>What is known about a key; never its secret (TC-ADM-005).</summary>
/// <param name="KeyId">The 8 characters after <c>ak_</c>.</param>
/// <param name="Name">The person or system the key belongs to; the actor of its audit events.</param>
/// <param name="CreatedAt">When it was created.</param>
/// <param name="LastUsedAt">Last successful use, to the minute; null before the first.</param>
/// <param name="RevokedAt">Null while the key is valid.</param>
public sealed record AdminKeyInfo(string KeyId, string Name, DateTimeOffset CreatedAt, DateTimeOffset? LastUsedAt, DateTimeOffset? RevokedAt);

/// <param name="Info">The stored key.</param>
/// <param name="Key">The whole key. This is the only time it exists.</param>
public sealed record AdminKeyCreated(AdminKeyInfo Info, SensitiveText Key);

/// <summary>
/// The admin keys in the tenant registry file, so that the CLI and the admin API work when the agent database is down
/// (DR-0151). Changes are audited and fail closed like those of the tenants; the methods throw
/// <see cref="TenantAdminException"/>.
/// </summary>
public interface IAdminKeyStore
{
    /// <summary>Longest name of a key.</summary>
    public const int MaxName = 100;

    Task<AdminKeyCreated> CreateAsync(string name, Actor actor, CancellationToken ct);

    Task<IReadOnlyList<AdminKeyInfo>> ListAsync(CancellationToken ct);

    /// <summary>The key stops working with the next request. Revoking a revoked key changes nothing.</summary>
    Task<AdminKeyInfo> RevokeAsync(string keyId, Actor actor, CancellationToken ct);

    /// <summary>
    /// The key behind a presented value, when it is a valid key that is not revoked; else null. Takes the same time for
    /// every wrong value.
    /// </summary>
    Task<AdminKeyInfo?> VerifyAsync(string? presented, CancellationToken ct);
}
