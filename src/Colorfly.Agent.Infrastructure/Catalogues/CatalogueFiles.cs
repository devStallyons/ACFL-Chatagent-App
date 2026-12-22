using Colorfly.Agent.Catalogue;
using Colorfly.Agent.Catalogue.Loading;
using Colorfly.Agent.Core.Queries;

namespace Colorfly.Agent.Infrastructure.Catalogues;

/// <summary>The catalogue of this process, read and checked once. A change needs a restart until the admin API can publish one (E14).</summary>
/// <param name="folder">The folder <c>catalogue</c>.</param>
/// <param name="acceptPlaceholders">True in development: views that no DBA has reviewed then only give a warning.</param>
/// <param name="views">To check the columns.</param>
internal sealed class CatalogueFiles(string folder, bool acceptPlaceholders, IAiViews views) : ICatalogue
{
    private const int MaxShownErrors = 10;

    private readonly Lazy<CatalogueLoadResult> loaded =
        new(() => CatalogueLoader.Load(folder, new() { AcceptPlaceholders = acceptPlaceholders, Views = views }));

    public bool Exists => CatalogueLoader.Exists(folder);

    /// <summary>The folder <c>catalogue</c> of the image.</summary>
    public string Folder => folder;

    public IReadOnlyList<Finding> Findings => loaded.Value.Findings;

    public CatalogueSnapshot Current => loaded.Value.Snapshot ?? throw new InvalidOperationException(
        "The catalogue has errors:\n" + string.Join('\n', Findings.Where(finding => finding.Level == FindingLevel.Error).Take(MaxShownErrors)));
}
