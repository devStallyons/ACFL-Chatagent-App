using Colorfly.Agent.Catalogue.Model;
using Colorfly.Agent.Core.Queries;

namespace Colorfly.Agent.Catalogue.Loading;

/// <summary>Where the catalogue is going to run.</summary>
public sealed record CatalogueLoadOptions
{
    /// <summary>Takes views that no DBA has reviewed. Only for development.</summary>
    public bool AcceptPlaceholders { get; init; }

    /// <summary>The views of <c>schema/ai-views.yaml</c>, to check every column. Null leaves that check out.</summary>
    public IAiViews? Views { get; init; }

    /// <summary>
    /// The version of a published bundle, <c>&lt;semver&gt;+&lt;gitsha7&gt;.&lt;sha256-12&gt;</c> (E06 §7.3); null for the files of the
    /// image, whose version is the semver and a hash of the files.
    /// </summary>
    public string? Version { get; init; }
}

/// <param name="Snapshot">The catalogue, or null when there is an error.</param>
/// <param name="Findings">Errors and warnings.</param>
/// <param name="CheckedObjects">Number of entries that were read.</param>
public sealed record CatalogueLoadResult(CatalogueSnapshot? Snapshot, IReadOnlyList<Finding> Findings, int CheckedObjects);

/// <summary>Reads and checks the catalogue files (FR-CAT-001, 002, 004).</summary>
public static class CatalogueLoader
{
    /// <param name="folder">The folder with <c>catalogue.yaml</c>.</param>
    /// <param name="options">Where it is going to run.</param>
    public static CatalogueLoadResult Load(string folder, CatalogueLoadOptions options)
    {
        ArgumentNullException.ThrowIfNull(folder);
        ArgumentNullException.ThrowIfNull(options);
        var findings = new List<Finding>();
        if (new CatalogueReader(folder, findings).Read() is not { } content)
        {
            return new(null, findings, 0);
        }

        // Entries that could not be read would give wrong findings about missing ids.
        var count = content.Reports.Count + content.Metrics.Count + content.Dimensions.Count + content.TimeDimensions.Count + content.Joins.Count
            + content.Objects.Count;
        if (findings.Exists(finding => finding.Level == FindingLevel.Error))
        {
            return new(null, findings, count);
        }

        new CatalogueRules(content, options, findings).Check();
        if (findings.Exists(finding => finding.Level == FindingLevel.Error))
        {
            return new(null, findings, count);
        }

        var snapshot = new CatalogueSnapshot(options.Version is { } version ? content with { Version = version } : content, published: options.Version is not null);
        if (snapshot.IndexText.Length > CatalogueIndex.MaxLength)
        {
            findings.Add(new(FindingLevel.Error, CatalogueReader.HeaderFile, "", $"the index for the prompt has {snapshot.IndexText.Length} characters; {CatalogueIndex.MaxLength} are allowed"));
            return new(null, findings, count);
        }

        return new(snapshot, findings, count);
    }

    /// <summary>Whether the folder has a catalogue at all.</summary>
    public static bool Exists(string folder) => File.Exists(Path.Combine(folder, CatalogueReader.HeaderFile));
}
