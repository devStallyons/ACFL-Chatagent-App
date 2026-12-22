namespace Colorfly.Agent.Core.Tenancy;

/// <summary>Online backup of the registry file (E02 §3.7 UC-TEN-06, FR-TEN-017). The key ring is not in it: it is backed up on its own.</summary>
public interface IRegistryBackup
{
    /// <summary>
    /// Copies the registry into <paramref name="destination"/>: a folder (an existing one, or a path that ends with a
    /// slash), which gets <c>tenants-&lt;yyyyMMddTHHmmssZ&gt;.db</c>, or a new file. Empty means the configured backup folder.
    /// </summary>
    /// <exception cref="TenantAdminException">
    /// <see cref="TenantAdminError.RegistryUnavailable"/> when the destination cannot be written to or the copy is not
    /// sound (nothing is left behind), <see cref="TenantAdminError.AuditUnavailable"/> when the copy is made but not audited.
    /// </exception>
    Task<BackupResult> BackupAsync(string? destination, Actor actor, CancellationToken ct);
}

/// <summary>The file of a registry backup.</summary>
/// <param name="Path">Absolute path of the file.</param>
/// <param name="SizeBytes">Its size.</param>
/// <param name="Sha256">SHA-256 of its content, lower-case hex.</param>
public sealed record BackupResult(string Path, long SizeBytes, string Sha256);
