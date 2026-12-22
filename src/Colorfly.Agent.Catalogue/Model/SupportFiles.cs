namespace Colorfly.Agent.Catalogue.Model;

/// <summary><c>catalogue.yaml</c>.</summary>
internal sealed record CatalogueHeader
{
    /// <summary>Semantic version of the content (BR-CAT-E06-11).</summary>
    public required string Version { get; init; }
}

/// <summary>An object the catalogue may read (BR-CAT-E06-01).</summary>
internal sealed record ReviewedObject
{
    public required string Name { get; init; }

    /// <summary>A DBA has confirmed that it changes nothing.</summary>
    public required bool ReadOnlyReviewed { get; init; }

    /// <summary>Nobody has reviewed it. Only a development environment accepts that.</summary>
    public bool DevelopmentPlaceholder { get; init; }

    public string? ReviewedBy { get; init; }

    public string? ReviewedOn { get; init; }

    /// <summary>Sets of columns that occur once. A join must end at one of them, or rows would be counted twice.</summary>
    public IReadOnlyList<IReadOnlyList<string>> UniqueKeys { get; init; } = [];

    public string? Notes { get; init; }
}

/// <summary><c>intent-map.yaml</c>: what users say and what it means.</summary>
internal sealed record IntentMapFile
{
    /// <summary>The KPIs of the catalogue with their names.</summary>
    public required IReadOnlyDictionary<string, KpiName> Kpis { get; init; }

    /// <summary>Words for sales that do not say which KPI is meant.</summary>
    public required IReadOnlyList<string> GenericSales { get; init; }

    /// <summary>Words that rank something, for example "top": without a KPI it is ranked by sales.</summary>
    public required RankingWords Ranking { get; init; }

    /// <summary>The KPIs that "sales" means, by role (BR-CAT-E06-17).</summary>
    public required IReadOnlyDictionary<string, IReadOnlyList<string>> RoleDefaults { get; init; }

    public required IReadOnlyList<Intent> Intents { get; init; }
}

internal sealed record KpiName
{
    public required LocalText Label { get; init; }

    /// <summary>Words that name the KPI itself, so that no default is needed.</summary>
    public required IReadOnlyList<string> Words { get; init; }
}

/// <param name="Says">Words that ask for an order, such as "best".</param>
/// <param name="Unless">Words for a measure that is not a KPI, such as a price. Then the order is by that measure.</param>
internal sealed record RankingWords(IReadOnlyList<string> Says, IReadOnlyList<string> Unless);

/// <param name="Says">Words or phrases of the user.</param>
/// <param name="Means">Words of the catalogue.</param>
internal sealed record Intent(IReadOnlyList<string> Says, IReadOnlyList<string> Means);

/// <summary><c>excluded-areas.yaml</c>: what the first release must not answer (DR-0226).</summary>
/// <param name="Id">Name of the area.</param>
/// <param name="Patterns">Regular expressions for ids, objects and titles.</param>
internal sealed record ExcludedArea(string Id, IReadOnlyList<string> Patterns);
