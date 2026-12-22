using Colorfly.Agent.Catalogue.Compile;
using Colorfly.Agent.Catalogue.Model;
using Colorfly.Agent.Catalogue.Search;
using Colorfly.Agent.Core.Catalogues;

namespace Colorfly.Agent.Catalogue;

/// <summary>One version of the catalogue. It never changes, so a run can use it from its beginning to its end.</summary>
public sealed class CatalogueSnapshot : ICatalogueSnapshot
{
    internal CatalogueSnapshot(CatalogueContent content, bool published = false)
    {
        Content = content;
        IsPublished = published;
        Graph = new(content.Joins);
        Compiler = new(content, Graph);
        Index = new(content, new(content));
        IndexText = CatalogueIndex.Write(content, Graph);
    }

    /// <summary>For example <c>1.0.0+1f0c9a2b3d4e</c>: the version of the files and the beginning of their hash.</summary>
    public string Version => Content.Version;

    /// <summary>The version of <c>catalogue.yaml</c>, such as <c>1.5.0</c>.</summary>
    public string Semver => Content.Semver;

    /// <summary>True for a bundle from the agent database (E14 §3.3); false for the files of the image.</summary>
    public bool IsPublished { get; }

    /// <summary>The business definitions of the bundle, if it has them.</summary>
    public string? Definitions => Content.Definitions;

    /// <summary>Ids of the reports, metrics and dimensions.</summary>
    public IReadOnlyList<string> EntryIds => [.. Content.Reports.Keys.Concat(Content.Metrics.Keys).Concat(Content.Dimensions.Keys).Order(StringComparer.Ordinal)];

    /// <summary>Counts for the admin API.</summary>
    public (int Reports, int Metrics, int Dimensions) Counts => (Content.Reports.Count, Content.Metrics.Count, Content.Dimensions.Count);

    /// <summary>The kind of an entry: <c>report</c>, <c>metric</c> or <c>dimension</c>; null when there is none with this id.</summary>
    public string? KindOf(string id) =>
        Content.Reports.ContainsKey(id) ? "report" : Content.Metrics.ContainsKey(id) ? "metric" : Content.Dimensions.ContainsKey(id) ? "dimension" : null;

    /// <summary>The entries that every role may use, for the prompt.</summary>
    public string IndexText { get; }

    internal CatalogueContent Content { get; }

    internal JoinGraph Graph { get; }

    internal MetricCompiler Compiler { get; }

    internal SearchIndex Index { get; }

    internal bool Reaches(MetricEntry metric, DimensionEntry dimension) => Reaches(Content, Graph, metric, dimension);

    /// <summary>Whether a metric, and everything it is made of, can be grouped and filtered by a dimension.</summary>
    internal static bool Reaches(CatalogueContent content, JoinGraph graph, MetricEntry metric, DimensionEntry dimension) =>
        (metric.AllowedFilters?.Contains(dimension.Id) ?? true)
        && (metric.Derived is { } derived
            ? derived.Inputs.All(input => Reaches(content, graph, content.Metrics[input.Metric], dimension))
            : graph.PathTo(dimension, metric.BaseView) is not null);
}
