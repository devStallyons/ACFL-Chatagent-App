using System.Text.Json.Nodes;
using Colorfly.Agent.Catalogue.Model;
using Colorfly.Agent.Core.Answers;
using Colorfly.Agent.Core.Conversations;
using Colorfly.Agent.Core.Language;
using Colorfly.Agent.Core.Results;
using Colorfly.Agent.Core.Runs.Events;
using Colorfly.Agent.Core.Tools;

namespace Colorfly.Agent.Catalogue.Tools;

/// <summary>
/// <c>explain_last_answer</c> (E08 UC-ANS-04, DR-0121): what the last answer of the thread was calculated from, out of the
/// stored query, its stored result and the catalogue. It reads no tenant data; the loop sends the explanation.
/// </summary>
internal sealed class ExplainLastAnswerTool(ICatalogue catalogue, IResultStore results, ICatalogueOverrides? overrides = null) : IToolBackend
{
    public string Name => ToolNames.ExplainLastAnswer;

    public async Task<ToolResult> ExecuteAsync(ToolCall toolCall, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(toolCall);
        if (toolCall.LastQuery?.Spec is not { } spec)
        {
            return ToolResult.Failure(new(ToolErrorCodes.NoPreviousAnswer, "There is no earlier answer in this conversation.", retryable: false))
                with { Explanation = Explanation.None };
        }

        var answer = spec.ResultHandle is { } handle ? await results.GetAnswerAsync(toolCall.Run.Caller, handle, ct) : null;
        var source = spec.Kind == SpecKind.Sql ? null : SourceOf(spec, answer, await catalogue.ViewAsync(overrides, toolCall.Run, ct), toolCall.Language);
        return ToolResult.Success(new JsonObject { ["explained"] = true, ["tier"] = spec.Tier }) with { Explanation = new(spec, answer, source) };
    }

    /// <summary>Labels of the stored answer where there is one; they are the ones the user saw, with personal data masked.</summary>
    private static AnswerSource SourceOf(QuerySpec spec, DataAnswer? answer, CatalogueView view, ReplyLanguage language)
    {
        var labels = answer?.Labels;
        IReadOnlyList<string> filters = labels is not null
            ? [.. labels.Filters.Select(InterpretationBuilder.FilterText)]
            : [.. spec.Filters.Select(filter => view.Dimension(filter.Dimension)?.Title.In(language) ?? filter.Dimension)]; // no values: they could be personal data
        if (spec.Kind == SpecKind.Report)
        {
            var report = spec.ReportId is { } id ? view.Report(id) : null;
            return new(
                report?.Title.In(language) ?? labels?.Title ?? spec.ReportId ?? "",
                report is null ? null : BackingOf(report, view, language),
                [],
                labels?.Grouping ?? [],
                filters);
        }

        var measures = spec.Metrics.Select(id => view.Metric(id) is { } metric
                ? new MeasureDefinition(metric.Title.In(language), metric.Description.In(language), UnitOf(id, metric, answer, language))
                : new MeasureDefinition(id, "", null))
            .ToList();
        IReadOnlyList<string> dimensions = labels?.Grouping
            ?? [.. spec.Dimensions.Select(id => view.Dimension(id)?.Title.In(language) ?? id)];
        return new(labels?.Title ?? string.Join(", ", measures.Select(measure => measure.Name)), null, measures, dimensions, filters);
    }

    /// <summary>The object a report reads, never its SQL: the view, or the metrics it is made of.</summary>
    private static string BackingOf(ReportEntry report, CatalogueView view, ReplyLanguage language) => report.Backing.Kind == BackingKind.View
        ? report.Backing.Object ?? report.Id
        : string.Join(", ", report.Backing.Metrics.Select(id => view.Metric(id)?.Title.In(language) ?? id));

    /// <summary>The unit the answer showed, or else the one of the catalogue.</summary>
    private static string? UnitOf(string id, MetricEntry metric, DataAnswer? answer, ReplyLanguage language) =>
        answer?.Units.FirstOrDefault(unit => unit.Field == id) is { } shown
            ? IndianFormatter.UnitOf(shown.Unit, shown.DisplayScale, language)
            : metric.Unit is { Length: > 0 } unit ? IndianFormatter.UnitOf(unit, null, language) : null;
}
