using Colorfly.Agent.Core.Tenancy;
using Colorfly.Agent.Infrastructure.Hosting;
using Colorfly.Agent.Infrastructure.Queries;

namespace Colorfly.Agent.Infrastructure.Catalogues;

/// <summary>
/// The views of <c>catalogue/schema/ai-views.yaml</c>, for the connection test of a tenant. Read for every test, so that
/// the CLI and the service need nothing but the folder.
/// </summary>
/// <param name="root">Setting <c>Colorfly:DataRoot</c>.</param>
internal sealed class CatalogueObjects(string root) : IReferencedObjects
{
    /// <summary>These have checks of their own, and two of them may be missing in the PoC (E02 §5.5).</summary>
    private static readonly string[] CheckedElsewhere =
        ["ai.data_freshness", AiViewsFile.UserScope, "ai.v_dynamic_report_registry", "ai.v_dynamic_report_columns"];

    /// <inheritdoc/>
    /// <remarks>Empty when the process has no data files.</remarks>
    public IReadOnlyList<ReferencedObject> GetReferencedObjects()
    {
        var folder = Path.Combine(root, "catalogue");
        return Directory.Exists(folder)
            ? [.. new AiViewsFile(new DataFolder(folder), AiViewsFile.Path).All
                .Select(view => view.Name).Except(CheckedElsewhere, StringComparer.OrdinalIgnoreCase)
                .Select(name => name.Split('.', 2)).Select(parts => new ReferencedObject(parts[0], parts[1]))]
            : [];
    }
}
