namespace Colorfly.Agent.Catalogue.Model;

/// <summary>Everything the files say, without drafts.</summary>
internal sealed record CatalogueContent
{
    public required string Version { get; init; }

    /// <summary>The version of <c>catalogue.yaml</c> alone.</summary>
    public string Semver { get; init; } = "";

    /// <summary>The business definitions of the folder (S2), when it has them.</summary>
    public string? Definitions { get; init; }

    public required IReadOnlyDictionary<string, ReportEntry> Reports { get; init; }

    public required IReadOnlyDictionary<string, MetricEntry> Metrics { get; init; }

    public required IReadOnlyDictionary<string, DimensionEntry> Dimensions { get; init; }

    public required IReadOnlyDictionary<string, TimeDimensionEntry> TimeDimensions { get; init; }

    public required IReadOnlyList<JoinEntry> Joins { get; init; }

    /// <summary>By name; case does not matter.</summary>
    public required IReadOnlyDictionary<string, ReviewedObject> Objects { get; init; }

    public required IntentMapFile Intents { get; init; }

    public required IReadOnlyList<ExcludedArea> ExcludedAreas { get; init; }

    public required IReadOnlySet<string> StopWords { get; init; }
}
