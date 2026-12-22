using Colorfly.Agent.Core.Catalogues;

namespace Colorfly.Agent.Catalogue.Search;

/// <summary>
/// Finds approved examples by their words with BM25 over question and tags (E06 §3.7 step 3), as the catalogue search finds
/// entries. A score is normalised to 0-1 by the score that the question would get as an example of its own. Only active
/// examples are in it.
/// </summary>
internal sealed class ExampleIndex
{
    // The usual constants of BM25, as in the catalogue search (E06 §3.6 step 2).
    private const double K1 = 1.2;

    private const double B = 0.75;

    private readonly List<Document> documents;
    private readonly Dictionary<string, int> counts;
    private readonly double averageLength;
    private readonly IReadOnlySet<string> stopWords;

    public ExampleIndex(IEnumerable<ApprovedExample> examples, IReadOnlySet<string>? stopWords = null)
    {
        ArgumentNullException.ThrowIfNull(examples);
        this.stopWords = stopWords ?? new HashSet<string>(StringComparer.Ordinal);
        documents =
        [
            .. examples.Where(example => example.Status == ApprovedExample.Active)
                .Select(example => new Document(example, [.. WordsOf(string.Join(' ', example.Tags.Prepend(example.Question)))])),
        ];
        counts = documents.SelectMany(document => document.Words.Distinct(StringComparer.Ordinal))
            .GroupBy(word => word, StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
        averageLength = documents.Count == 0 ? 1 : Math.Max(1, documents.Average(document => document.Words.Count));
    }

    public static ExampleIndex Empty { get; } = new([]);

    /// <summary>Active examples in it.</summary>
    public int Count => documents.Count;

    /// <summary>The best <paramref name="k"/> examples with a score of at least <paramref name="minScore"/>, the best first, then by question.</summary>
    public IReadOnlyList<ApprovedExample> Nearest(string question, int k, double minScore)
    {
        ArgumentNullException.ThrowIfNull(question);
        var query = WordsOf(question).Distinct(StringComparer.Ordinal).ToList();
        if (k <= 0 || query.Count == 0 || documents.Count == 0)
        {
            return [];
        }

        // The best possible score: an example of exactly the words of the question.
        var best = query.Sum(word => Rarity(word) * Saturate(1, query.Count / averageLength));
        return
        [
            .. documents.Select(document => document.Example with { Score = Math.Round(Math.Min(1, ScoreOf(document, query) / best), 4) })
                .Where(example => example.Score > 0 && example.Score >= minScore)
                .OrderByDescending(example => example.Score).ThenBy(example => example.Question, StringComparer.Ordinal)
                .Take(k),
        ];
    }

    private double ScoreOf(Document document, List<string> query) => query.Sum(word =>
    {
        var count = document.Words.Count(other => other == word);
        return count == 0 ? 0 : Rarity(word) * Saturate(count, document.Words.Count / averageLength);
    });

    private double Rarity(string word)
    {
        var count = counts.GetValueOrDefault(word);
        return Math.Log(1 + ((documents.Count - count + 0.5) / (count + 0.5)));
    }

    private static double Saturate(double count, double length) => count * (K1 + 1) / (count + (K1 * (1 - B + (B * length))));

    private IEnumerable<string> WordsOf(string text) => QueryWords.Split(text).Where(word => !stopWords.Contains(word));

    private sealed record Document(ApprovedExample Example, List<string> Words);
}
