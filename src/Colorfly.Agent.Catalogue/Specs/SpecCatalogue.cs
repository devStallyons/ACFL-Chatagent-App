using Colorfly.Agent.Core.Conversations;
using Colorfly.Agent.Core.Runs;

namespace Colorfly.Agent.Catalogue.Specs;

/// <inheritdoc cref="ISpecCatalogue"/>
internal sealed class SpecCatalogue(ICatalogue catalogue, ICatalogueOverrides? overrides = null) : ISpecCatalogue
{
    public async Task<SpecCheck> CheckAsync(TenantUserContext caller, QuerySpec spec, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(spec);
        var view = await catalogue.ViewAsync(overrides, caller, ct);
        try
        {
            return SpecCheck.Passed(new SpecChecker(view).Check(spec));
        }
        catch (SpecException ex)
        {
            return SpecCheck.Failed(ex.Error);
        }
    }
}
