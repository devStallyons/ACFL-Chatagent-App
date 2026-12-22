using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Colorfly.Agent.Core.Catalogues;
using Colorfly.Agent.Core.Conversations;
using Colorfly.Agent.Core.Queries;
using Colorfly.Agent.Infrastructure.Hosting;
using Microsoft.Extensions.Options;

namespace Colorfly.Agent.Infrastructure.Queries;

/// <summary>
/// Chooses the views that fit a question, so that the model gets no more of the schema than it needs (E07 §3.3). Views that
/// only code of ours may read are never in it.
/// </summary>
/// <param name="store">
/// The approved examples (FR-CAT-011): the nearest come first. The examples of <c>schema/ai-views.yaml</c> fill the rest when
/// their views are in the context.
/// </param>
internal sealed partial class Tier3ContextBuilder(
    AiViewsFile views, DataFolder files, ITokenEstimator tokens, IOptions<QueryOptions> options, IExampleStore? store = null)
    : ITier3ContextBuilder
{
    private const string RulesFile = "prompts/tier3-rules.md";

    /// <summary>Views by rank; the others come in as partners of their joins.</summary>
    private const int RankedViews = 6;

    private const int MaxExamples = 5;

    // The usual constants of BM25.
    private const double K1 = 1.2;

    private const double B = 0.75;

    private readonly Tier3Options options = options.Value.Tier3;

    private readonly Lazy<Content> content = new(() => Load(views, files));

    public JsonObject Build(string question, IReadOnlyList<string> hits)
    {
        ArgumentNullException.ThrowIfNull(question);
        ArgumentNullException.ThrowIfNull(hits);
        var (documents, examples, rules) = content.Value;
        var ranked = Rank(documents, [.. WordsOf(string.Join(' ', hits.Prepend(question))).Distinct()]);
        var chosen = ranked.Take(Math.Min(RankedViews, options.ContextMaxViews)).ToList();
        foreach (var partner in chosen.SelectMany(view => view.Joins).Select(join => ranked.Find(view => view.Name == join.View)).OfType<AiView>().ToList())
        {
            if (chosen.Count < options.ContextMaxViews && !chosen.Contains(partner))
            {
                chosen.Add(partner);
            }
        }

        var left = options.ContextMaxTokens - tokens.Estimate(rules);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var described = new JsonArray();
        foreach (var view in chosen)
        {
            var node = Describe(view, chosen);
            var size = tokens.Estimate(node.ToJsonString());
            if (size <= left) // a long view may not fit where a shorter one still does
            {
                left -= size;
                names.Add(view.Name);
                described.Add((JsonNode)node);
            }
        }

        var samples = new JsonArray();
        var approved = store?.Nearest(question, MaxExamples).Select(example => (example.Question, example.Sql)) ?? [];
        var fromFile = examples.Where(example => example.Views.All(names.Contains)).Select(example => (example.Example.Question, example.Example.Sql));
        foreach (var (asked, sql) in approved.Concat(fromFile).DistinctBy(example => example.Sql, StringComparer.Ordinal).Take(MaxExamples))
        {
            var node = new JsonObject { ["question"] = asked, ["sql"] = sql };
            var size = tokens.Estimate(node.ToJsonString());
            if (size <= left)
            {
                left -= size;
                samples.Add((JsonNode)node);
            }
        }

        return new() { ["views"] = described, ["examples"] = samples, ["rules"] = rules };
    }

    private static Content Load(AiViewsFile views, DataFolder files)
    {
        var readable = views.All.Where(view => view.ScopeNeutral || view.Scope.Count > 0)
            .Select(view => new Document(view, [.. WordsOf(string.Join(' ', TextOf(view)))]))
            .ToList();
        var examples = views.Examples.Select(example => (example, ViewName().Matches(example.Sql).Select(match => match.Value).Distinct().ToList())).ToList();
        return new(readable, examples, files.ReadPrompt(RulesFile).Text);

        static IEnumerable<string> TextOf(AiView view) =>
            view.Columns.SelectMany(column => new[] { column.Name, column.Description }).Prepend(view.Description).Prepend(view.Name);
    }

    /// <summary>All views, the best first. Views without any common word keep the order of the file.</summary>
    private static List<AiView> Rank(IReadOnlyList<Document> documents, IReadOnlyList<string> words)
    {
        var average = documents.Average(document => document.Words.Count);
        var weights = words.ToDictionary(word => word, word =>
        {
            var count = documents.Count(document => document.Words.Contains(word));
            return Math.Log(1 + ((documents.Count - count + 0.5) / (count + 0.5)));
        });
        return [.. documents.OrderByDescending(ScoreOf).Select(document => document.View)];

        double ScoreOf(Document document) => words.Sum(word =>
        {
            var count = document.Words.Count(other => other == word);
            return weights[word] * count * (K1 + 1) / (count + (K1 * (1 - B + (B * document.Words.Count / average))));
        });
    }

    private static JsonObject Describe(AiView view, List<AiView> chosen)
    {
        var node = new JsonObject
        {
            ["name"] = view.Name,
            ["description"] = view.Description,
            ["columns"] = new JsonArray([.. view.Columns.Select(column => (JsonNode)(
                $"{column.Name} {column.SqlType}: {column.Description}{(column.Pii == "none" ? "" : " (personal data; do not select unless the user asked for it)")}"))]),
        };
        var joins = view.Joins.Where(join => chosen.Exists(other => other.Name == join.View))
            .Select(join => (JsonNode)$"{join.View} ON {string.Join(" AND ", join.On.Select(pair => $"{pair.Key} = {pair.Value}"))}").ToArray();
        if (joins.Length > 0)
        {
            node["joins"] = new JsonArray(joins);
        }

        return node;
    }

    /// <summary>Words in lower case without a plural s.</summary>
    private static IEnumerable<string> WordsOf(string text) =>
        Word().Matches(text.ToLowerInvariant()).Select(match => match.Value is { Length: > 3 } word && word.EndsWith('s') ? word[..^1] : match.Value);

    [GeneratedRegex(@"[\p{L}\p{N}]+", RegexOptions.CultureInvariant)]
    private static partial Regex Word();

    [GeneratedRegex(@"\bai\.\w+", RegexOptions.CultureInvariant)]
    private static partial Regex ViewName();

    private sealed record Document(AiView View, List<string> Words);

    private sealed record Content(IReadOnlyList<Document> Documents, IReadOnlyList<(SqlExample Example, List<string> Views)> Examples, string Rules);
}
