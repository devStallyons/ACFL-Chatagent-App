namespace Colorfly.Agent.Core.Tenancy;

/// <summary>
/// One tenant in the registry snapshot. Deleted tenants are included. The secret hashes and the encrypted password
/// are internal, so no other code can print, log or serialise them.
/// </summary>
public sealed class TenantEntry
{
    public required Guid TenantId { get; init; }

    public required string Identifier { get; init; }

    public required string DisplayName { get; init; }

    public required TenantStatus Status { get; init; }

    public TenantSettings Settings { get; init; } = TenantSettings.Default;

    /// <summary>Registry generation this entry was read from.</summary>
    public long RegistryGeneration { get; init; }

    /// <summary>Not set for a deleted tenant.</summary>
    internal TenantSecretHash? CurrentSecret { get; init; }

    internal TenantSecretHash? PreviousSecret { get; init; }

    /// <summary>The previous secret counts only before this time (BR-TEN-E02-13).</summary>
    internal DateTimeOffset? PreviousValidUntil { get; init; }

    /// <summary>Not set for a deleted tenant.</summary>
    internal TenantDbTarget? Database { get; init; }
}

/// <summary>A stored secret hash, split into pepper version and HMAC (BR-TEN-E02-09).</summary>
internal sealed class TenantSecretHash(int pepperVersion, byte[] hmac)
{
    public int PepperVersion { get; } = pepperVersion;

    public byte[] Hmac { get; } = hmac;
}

/// <summary>Where the tenant database is and how to log in; the password stays encrypted. A class, so that nothing prints it.</summary>
internal sealed class TenantDbTarget
{
    public required string Host { get; init; }

    public required int Port { get; init; }

    public required string Database { get; init; }

    public required string Username { get; init; }

    public required byte[] EncryptedPassword { get; init; }

    public required SqlEncryptMode Encrypt { get; init; }

    public string? HostNameInCertificate { get; init; }

    /// <summary>The connection is encrypted, but the server certificate is not checked (client decision of 2026-12-17).</summary>
    public bool TrustServerCertificate { get; init; }

    /// <summary>Whether both describe the same connection, including the same stored password.</summary>
    public bool SameAs(TenantDbTarget other) =>
        Host == other.Host
        && Port == other.Port
        && Database == other.Database
        && Username == other.Username
        && Encrypt == other.Encrypt
        && HostNameInCertificate == other.HostNameInCertificate
        && TrustServerCertificate == other.TrustServerCertificate
        && EncryptedPassword.AsSpan().SequenceEqual(other.EncryptedPassword);
}
