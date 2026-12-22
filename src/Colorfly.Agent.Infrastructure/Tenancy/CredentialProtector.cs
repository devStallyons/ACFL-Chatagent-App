using System.Security.Cryptography;
using System.Text;
using Colorfly.Agent.Core.Tenancy;
using Microsoft.AspNetCore.DataProtection;

namespace Colorfly.Agent.Infrastructure.Tenancy;

/// <summary>
/// Encrypts the SQL password of a tenant (BR-TEN-E02-10). The tenant id is part of the purpose, so the ciphertext of one
/// tenant cannot be decrypted for another one.
/// </summary>
internal sealed class CredentialProtector(IDataProtectionProvider provider, KeyRing keyRing)
{
    private const string Purpose = "Colorfly.Tenancy.SqlCredential.v1";

    /// <exception cref="RegistryException">The key ring or its certificate cannot be used.</exception>
    public byte[] Protect(Guid tenantId, SensitiveText password)
    {
        keyRing.EnsureUsable();
        try
        {
            return ProtectorOf(tenantId).Protect(Encoding.UTF8.GetBytes(password.Reveal()));
        }
        catch (CryptographicException)
        {
            throw new RegistryException(RegistryProblem.Refused, "The key ring is not readable.");
        }
    }

    /// <summary>The plain password, or null when it cannot be decrypted: key or certificate missing, or a foreign ciphertext.</summary>
    public string? TryUnprotect(Guid tenantId, byte[] encrypted)
    {
        try
        {
            keyRing.EnsureUsable();
            return Encoding.UTF8.GetString(ProtectorOf(tenantId).Unprotect(encrypted));
        }
        catch (Exception ex) when (ex is CryptographicException or RegistryException)
        {
            return null;
        }
    }

    private IDataProtector ProtectorOf(Guid tenantId) => provider.CreateProtector(Purpose, tenantId.ToString("D"));
}
