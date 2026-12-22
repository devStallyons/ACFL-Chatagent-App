using System.Diagnostics.CodeAnalysis;

namespace Colorfly.Agent.Core.Tenancy;

/// <summary>
/// Tenant data was asked for without a tenant (E15 §3.1 E1, AC-E15-02). It is a bug: nothing is sent to the database and
/// the request ends with 500 <c>INTERNAL</c>.
/// </summary>
public sealed class TenantContextMissingException : Exception
{
    public TenantContextMissingException()
        : base("Tenant data was asked for without a tenant context.")
    {
    }

    public TenantContextMissingException(string message)
        : base(message)
    {
    }

    public TenantContextMissingException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>The tenant id, or this exception when there is none.</summary>
    /// <exception cref="TenantContextMissingException"><paramref name="tenantId"/> is empty.</exception>
    public static Guid Require(Guid tenantId) => tenantId == Guid.Empty ? throw new TenantContextMissingException() : tenantId;

    /// <summary>The tenant id of <paramref name="tenant"/>, or this exception when there is none.</summary>
    /// <exception cref="TenantContextMissingException"><paramref name="tenant"/> is null or has no id.</exception>
    public static Guid Require([NotNull] TenantContext? tenant) =>
        tenant is null ? throw new TenantContextMissingException() : Require(tenant.TenantId);

    /// <summary>The tenant id of <paramref name="caller"/>, or this exception when there is none.</summary>
    /// <exception cref="TenantContextMissingException"><paramref name="caller"/> is null or has no tenant.</exception>
    public static Guid Require([NotNull] Runs.TenantUserContext? caller) =>
        caller?.Tenant is null ? throw new TenantContextMissingException() : Require(caller.Tenant.TenantId);
}
