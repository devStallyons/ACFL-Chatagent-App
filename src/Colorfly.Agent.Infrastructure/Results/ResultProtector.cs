using System.Security.Cryptography;
using Colorfly.Agent.Core.Runs;
using Colorfly.Agent.Infrastructure.Tenancy;
using Microsoft.AspNetCore.DataProtection;

namespace Colorfly.Agent.Infrastructure.Results;

/// <summary>
/// Encrypts the rows of stored results with the key ring (DR-0106). The tenant id is part of the purpose, so the rows of
/// one tenant cannot be decrypted for another one.
/// </summary>
internal sealed class ResultProtector(IDataProtectionProvider provider, KeyRing keyRing)
{
    private const string Purpose = "colorfly.results.";

    /// <exception cref="RunStoreException">The key ring or its certificate cannot be used.</exception>
    public byte[] Protect(Guid tenantId, byte[] rows) => Use(tenantId, protector => protector.Protect(rows));

    /// <exception cref="RunStoreException">The key is missing, or the data was changed or belongs to another tenant.</exception>
    public byte[] Unprotect(Guid tenantId, byte[] encrypted) => Use(tenantId, protector => protector.Unprotect(encrypted));

    private byte[] Use(Guid tenantId, Func<IDataProtector, byte[]> action)
    {
        try
        {
            keyRing.EnsureUsable();
            return action(provider.CreateProtector(Purpose + tenantId.ToString("D")));
        }
        catch (Exception ex) when (ex is CryptographicException or RegistryException)
        {
            throw new RunStoreException("The stored results cannot be encrypted or decrypted: check the key ring.");
        }
    }
}
