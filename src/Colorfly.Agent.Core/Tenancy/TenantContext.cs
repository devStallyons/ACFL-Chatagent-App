namespace Colorfly.Agent.Core.Tenancy;

/// <summary>Which of the two valid secrets a request presented. Background work presents none.</summary>
public enum SecretSlot
{
    None,
    Current,
    Previous,
}

/// <summary>
/// The tenant a request or job works for, and the only source of tenant identity after authentication (FR-SEC-001).
/// Contains no hash and no ciphertext.
/// </summary>
public sealed record TenantContext(
    Guid TenantId, string Identifier, string DisplayName, TenantSettings Settings, SecretSlot SecretSlot, long RegistryGeneration)
{
    /// <summary>Context of an authenticated request.</summary>
    /// <exception cref="InvalidOperationException">The secret did not match, or the tenant is not enabled (BR-TEN-E02-13).</exception>
    public static TenantContext ForRequest(TenantEntry entry, SecretCheckResult secret)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return Create(entry, secret switch
        {
            SecretCheckResult.Current => SecretSlot.Current,
            SecretCheckResult.Previous => SecretSlot.Previous,
            _ => throw new InvalidOperationException("The request is not authenticated."),
        });
    }

    /// <summary>Context of a job or schedule, which has no secret.</summary>
    /// <exception cref="InvalidOperationException">The tenant is not enabled.</exception>
    public static TenantContext ForBackgroundWork(TenantEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return Create(entry, SecretSlot.None);
    }

    private static TenantContext Create(TenantEntry entry, SecretSlot slot) =>
        entry.Status == TenantStatus.Enabled
            ? new(entry.TenantId, entry.Identifier, entry.DisplayName, entry.Settings, slot, entry.RegistryGeneration)
            : throw new InvalidOperationException("The tenant is not enabled.");
}
