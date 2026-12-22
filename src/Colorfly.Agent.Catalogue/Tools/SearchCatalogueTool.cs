using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Colorfly.Agent.Catalogue.Compile;
using Colorfly.Agent.Catalogue.Model;
using Colorfly.Agent.Catalogue.Running;
using Colorfly.Agent.Catalogue.Search;
using Colorfly.Agent.Core.Conversations;
using Colorfly.Agent.Core.Language;
using Colorfly.Agent.Core.Queries;
using Colorfly.Agent.Core.Tools;

namespace Colorfly.Agent.Catalogue.Tools;

/// <summary>
/// <c>search_catalogue</c> (FR-CAT-010). Its result has text of the catalogue files only, and the newest days of the data
/// when it offers SQL.
/// </summary>
/// <param name="dates">
/// The days of the run (BR-AGT-E05-20), checked where the dates are text. Model SQL may not read <c>ai.data_freshness</c>:
/// on a text date column its MAX() can lie months behind.
/// </param>
internal sealed partial class SearchCatalogueTool(
    ICatalogue catalogue, ITier3ContextBuilder tier3, ICatalogueOverrides? overrides = null, FreshnessReader? dates = null) : IToolBackend
{
    private const int MaxLabel = 80;

    public string Name => ToolNames.SearchCatalogue;

    public async Task<ToolResult> ExecuteAsync(ToolCall toolCall, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(toolCall);
        var input = ToolArguments.Read<SearchArguments>(toolCall.Arguments);
        var view = await catalogue.ViewAsync(overrides, toolCall.Run, ct);
        var result = CatalogueSearch.Search(view, input.Query, toolCall.Question, Enum.Parse<EntryKind>(input.Kind, ignoreCase: true));
        var sqlAllowed = !result.Found && ToolRegistry.MayUseTier3(toolCall.Run.Caller);
        var body = new JsonObject
        {
            ["matches"] = new JsonArray([.. result.Hits.Select(hit => (JsonNode)Describe(hit, view))]),
            ["tier3Allowed"] = sqlAllowed,
        };
        if (result.DefaultKpis.Count > 0)
        {
            body["defaultKpi"] = new JsonObject
            {
                ["kpi"] = string.Join('+', result.DefaultKpis),
                ["label"] = KpiNames.LabelOf(result.DefaultKpis, view.Snapshot.Content, ReplyLanguage.English),
                ["reason"] = "role_default",
            };
        }

        if (result.Ambiguous.Count > 0)
        {
            body["ambiguity"] = new JsonObject { ["between"] = ToArray(result.Ambiguous.Select(hit => hit.Entry.Id)) };
        }

        if (sqlAllowed)
        {
            var context = tier3.Build(input.Query, [.. result.Hits.Select(hit => $"{hit.Entry.Id} {hit.Entry.Title.En}")]);
            if (dates is not null && await dates.ReadAsync(toolCall.Run, ct) is { Count: > 0 } days)
            {
                // The names come from the tenant database: only plain keys, so that no text of it reaches the model.
                context["newestDays"] = new JsonObject([.. days.Where(day => DatasetKey().IsMatch(day.Key)).OrderBy(day => day.Key, StringComparer.Ordinal).Select(day =>
                    KeyValuePair.Create(day.Key, (JsonNode?)day.Value?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)))]);
            }

            body["tier3Context"] = context;
        }

        return ToolResult.Success(body) with
        {
            Tier3Allowed = sqlAllowed,
            Choices = [.. result.Ambiguous.Select(hit => ChoiceOf(hit.Entry, toolCall.Language))],
            Summary = new() { ["matches"] = ToArray(result.Hits.Select(hit => hit.Entry.Id)), ["tier3Allowed"] = sqlAllowed },
        };
    }

    private static ClarificationChoice ChoiceOf(CatalogueEntry entry, ReplyLanguage language)
    {
        var title = entry.Title.In(language);
        return new(title.Length <= MaxLabel ? title : title[..MaxLabel], entry.Id);
    }

    private static JsonObject Describe(SearchHit hit, CatalogueView view)
    {
        var entry = new JsonObject { ["id"] = hit.Entry.Id, ["title"] = hit.Entry.Title.En, ["score"] = Math.Round(hit.Score, 2) };
        if (hit.Entry is ReportEntry report)
        {
            entry["kind"] = "report";
            entry["description"] = report.Description.En;
            entry["rows"] = report.Grain;
            entry["parameters"] = new JsonArray([.. report.Parameters.Select(parameter => (JsonNode)Describe(parameter))]);
            entry["defaultTimeRange"] = report.DefaultTimeRange is { } preset ? JsonSerializer.SerializeToNode(preset) : "has no period";
        }
        else if (hit.Entry is MetricEntry metric)
        {
            entry["kind"] = "metric";
            entry["description"] = metric.Description.En;
            entry["unit"] = metric.Type == FieldType.Percent ? "%" : metric.Unit;
            entry["dimensions"] = ToArray(view.Dimensions.Where(dimension => view.Snapshot.Reaches(metric, dimension)).Select(dimension => dimension.Id));
            entry["timeGrains"] = ToArray(GrainsOf(metric, view.Snapshot.Content).Select(TimeGrains.ColumnOf).OfType<string>());
            entry["defaultTimeRange"] = JsonSerializer.SerializeToNode(metric.DefaultTimeRange);
            entry["definitionToConfirm"] = metric.OpenDecision is not null;
        }

        return entry;
    }

    private static JsonObject Describe(ReportParameter parameter)
    {
        var item = new JsonObject
        {
            ["name"] = parameter.Name,
            ["type"] = JsonNamingPolicy.SnakeCaseLower.ConvertName(parameter.Type.ToString()),
            ["required"] = parameter.Required,
        };
        if (parameter.Description is { } description)
        {
            item["description"] = description;
        }

        if (parameter.Default is { } standard)
        {
            item["default"] = standard.DeepClone();
        }

        if (parameter.AllowedValues.Count > 0)
        {
            item["allowedValues"] = ToArray(parameter.AllowedValues.Select(value => value.Value));
        }

        if (parameter.Op == QueryOperator.Contains)
        {
            item["match"] = "a part of the name: every name that contains the value";
        }
        else if (parameter.Op == QueryOperator.In)
        {
            item["match"] = "one name, or several with commas between them, for example \"A, B\"";
        }

        if (parameter.Type == ParameterType.Lookup)
        {
            item["lookupDimension"] = parameter.Filter;
        }

        return item;
    }

    private static IEnumerable<TimeGrain> GrainsOf(MetricEntry metric, CatalogueContent content) => metric.Derived switch
    {
        null => content.TimeDimensions[metric.TimeDimension].Grains,
        { HasOwnPeriod: true } => [],
        { } derived => derived.Inputs.Select(input => (IEnumerable<TimeGrain>)content.TimeDimensions[content.Metrics[input.Metric].TimeDimension].Grains)
            .Aggregate((a, b) => a.Intersect(b)),
    };

    private static JsonArray ToArray(IEnumerable<string> texts) => new([.. texts.Select(text => (JsonNode)text)]);

    [GeneratedRegex("^[a-z][a-z0-9_]{0,39}$", RegexOptions.CultureInvariant)]
    private static partial Regex DatasetKey();
}
