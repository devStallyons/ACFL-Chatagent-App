using Colorfly.Agent.Core.Tenancy;

namespace Colorfly.Agent.Api.Admin;

/// <summary>
/// The tenant that a route under <c>/tenants/{identifier}/...</c> works on. The same rule as the CLI (<c>--tenant</c>): an
/// unknown or deleted tenant is 404, one that is not enabled 409.
/// </summary>
internal static class AdminTenantScope
{
    /// <summary>The registry row of an enabled tenant; for work that needs only its id.</summary>
    public static async Task<TenantDetail> EnabledAsync(HttpContext http, string identifier)
    {
        http.GetAdminAudit().Target["identifier"] = identifier;
        var tenant = await http.RequestServices.GetRequiredService<ITenantAdmin>().GetAsync(identifier, http.RequestAborted);
        return tenant.Status switch
        {
            TenantStatus.Enabled => tenant,
            TenantStatus.Deleted => throw new TenantAdminException(TenantAdminError.NotFound, "There is no tenant with this identifier."),
            _ => throw new TenantAdminException(TenantAdminError.Conflict, "The tenant is not enabled."),
        };
    }

    /// <summary>
    /// The tenant as the service has loaded it, for work on its database or its users. A tenant that was enabled a moment ago
    /// can be missing for up to one refresh of the registry (FR-TEN-011): then 503, and a repetition succeeds.
    /// </summary>
    public static async Task<TenantContext> ContextAsync(HttpContext http, string identifier)
    {
        var tenant = await EnabledAsync(http, identifier);
        return http.RequestServices.GetRequiredService<ITenantRegistry>().TryGetById(tenant.TenantId, out var entry) && entry.Status == TenantStatus.Enabled
            ? TenantContext.ForBackgroundWork(entry)
            : throw new TenantAdminException(TenantAdminError.RegistryUnavailable, "The service has not loaded the tenant yet; try again in a minute.");
    }
}
