using Colorfly.Agent.Core.Runs;

namespace Colorfly.Agent.Catalogue;

/// <summary>How tools reach the catalogue of a run: the version it started with, and the overrides of its tenant.</summary>
public static class CatalogueAccess
{
    /// <summary>The snapshot the run was pinned to when it started (BR-CAT-E06-13); the current one before that.</summary>
    public static CatalogueSnapshot For(this ICatalogue catalogue, RunContext run)
    {
        ArgumentNullException.ThrowIfNull(catalogue);
        ArgumentNullException.ThrowIfNull(run);
        return run.Data?.Catalogue as CatalogueSnapshot ?? catalogue.Current;
    }

    /// <summary>The catalogue as the user of the run sees it.</summary>
    internal static async ValueTask<CatalogueView> ViewAsync(this ICatalogue catalogue, ICatalogueOverrides? overrides, RunContext run, CancellationToken ct) =>
        new(catalogue.For(run), run.Caller.Role, overrides is null ? null : await overrides.ForTenantAsync(run.Caller.Tenant.TenantId, ct));

    /// <summary>The current catalogue as a user sees it, for work outside a run such as a schedule.</summary>
    internal static async ValueTask<CatalogueView> ViewAsync(this ICatalogue catalogue, ICatalogueOverrides? overrides, TenantUserContext caller, CancellationToken ct) =>
        new(catalogue.Current, caller.Role, overrides is null ? null : await overrides.ForTenantAsync(caller.Tenant.TenantId, ct));
}
