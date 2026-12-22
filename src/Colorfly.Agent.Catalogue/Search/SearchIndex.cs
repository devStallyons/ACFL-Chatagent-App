using Colorfly.Agent.Catalogue.Model;

namespace Colorfly.Agent.Catalogue.Search;

/// <param name="Entry">A report or metric.</param>
/// <param name="Score">0-1.</param>
internal sealed record SearchHit(CatalogueEntry Entry, double Score);

/// <summary>Finds entries by their words with BM25 (E06 §3.6 step 2). No model and no network, and always the same result.</summary>
internal sealed class SearchIndex
{
    private const double K1 = 1.2;
    private const double B = 0.75;

    /// <summary>A word that no entry has is usually a name, for example of a dealer. It should not spoil the score.</summary>
    private const double UnknownWord = 0.4;

    /// <summary>How much of a score depends on the title: "activation" fits "Activation units" better than "Gap activation - tertiary".</summary>
    private const double TitleShare = 0.2;

    /// <summary>
    /// The least score of an entry whose own words are the whole question. "Dealer list" would find every entry about dealers
    /// otherwise, because "list" says nothing by itself.
    /// </summary>
    private const double OwnWords = 0.9;

    private readonly List<Document> documents;
    private readonly Dictionary<string, double> rarity;
    private readonly double averageLength;

    public SearchIndex(CatalogueContent content, QueryWords words)
    {
        Words = words;
        documents =
        [
            .. content.Reports.Values.Select(report => Read(report, report.Description, report.ExampleQuestions)),
            .. content.Metrics.Values.Select(metric => Read(metric, metric.Description, metric.ExampleQuestions)),
        ];
        averageLength = documents.Count == 0 ? 1 : documents.Average(document => document.Length);
        rarity = documents.SelectMany(document => document.Weights.Keys).GroupBy(word => word, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => Math.Log(1 + ((documents.Count - group.Count() + 0.5) / (group.Count() + 0.5))), StringComparer.Ordinal);

        Document Read(CatalogueEntry entry, LocalText description, IReadOnlyList<string> questions)
        {
            var weights = new Dictionary<string, double>(StringComparer.Ordinal);
            Add($"{entry.Id.Replace('_', ' ')} {entry.Title.En} {entry.Title.Hi}", 3);
            Add(string.Join(" . ", entry.Synonyms.All), 3);
            Add(string.Join(" . ", questions), 1.5);
            Add($"{description.En} {description.Hi}", 1);
            var phrases = entry.Synonyms.All.Concat(questions).Append(entry.Title.En).Append(entry.Title.Hi ?? "").Select(QueryWords.Split).ToList();
            return new(entry, weights, weights.Count, QueryWords.Split(entry.Title.En).ToHashSet(StringComparer.Ordinal), phrases);

            // Once per field: an entry with a word in ten synonyms does not fit ten times better.
            void Add(string text, double weight)
            {
                foreach (var word in words.Of(text).Distinct(StringComparer.Ordinal))
                {
                    weights[word] = weights.GetValueOrDefault(word) + weight;
                }
            }
        }
    }

    public QueryWords Words { get; }

    /// <param name="question">The question as it was written.</param>
    /// <param name="query">Words from <see cref="QueryWords.Expand"/>.</param>
    /// <param name="visible">Which entries the user may see.</param>
    /// <returns>All entries with a score, the best first, then by id.</returns>
    public IReadOnlyList<SearchHit> Search(string question, IReadOnlyCollection<string> query, Func<CatalogueEntry, bool> visible)
    {
        var all = QueryWords.Split(question);
        var best = query.Sum(word => rarity.GetValueOrDefault(word, UnknownWord)) * BestOfWord;
        return
        [
            .. documents.Where(document => visible(document.Entry))
                .Select(document => new SearchHit(document.Entry, Math.Round(WithOwnWords(document, best == 0 ? 0 : Math.Min(1, ScoreOf(document, query) / best) * TitleFactor(document, query)), 4)))
                .Where(hit => hit.Score > 0)
                .OrderByDescending(hit => hit.Score).ThenBy(hit => hit.Entry.Id, StringComparer.Ordinal),
        ];

        double WithOwnWords(Document document, double score) =>
            document.Phrases.Exists(phrase => Words.IsJust(all, phrase)) ? OwnWords + ((1 - OwnWords) * score) : score;
    }

    /// <summary>What a word gives that is in title and synonyms of an entry of average length: the best possible match.</summary>
    private static double BestOfWord => Saturate(6, 1);

    private double ScoreOf(Document document, IEnumerable<string> query) => query.Sum(word =>
        document.Weights.TryGetValue(word, out var weight) ? rarity[word] * Saturate(weight, document.Length / averageLength) : 0);

    private static double TitleFactor(Document document, IReadOnlyCollection<string> query) => document.Title.Count == 0
        ? 1
        : 1 - TitleShare + (TitleShare * document.Title.Count(query.Contains) / document.Title.Count);

    private static double Saturate(double weight, double length) => weight * (K1 + 1) / (weight + (K1 * (1 - B + (B * length))));

    private sealed record Document(CatalogueEntry Entry, Dictionary<string, double> Weights, double Length, HashSet<string> Title, List<string[]> Phrases);
}
