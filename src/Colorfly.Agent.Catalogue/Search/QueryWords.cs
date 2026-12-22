using System.Globalization;
using System.Text;
using Colorfly.Agent.Catalogue.Model;

namespace Colorfly.Agent.Catalogue.Search;

/// <summary>Splits texts into words and knows what users mean with them (E06 §3.6 steps 1 and 1a). Hindi and Hinglish included.</summary>
internal sealed class QueryWords
{
    private readonly HashSet<string> stopWords;
    private readonly List<(string[] Says, string[] Means)> intents;
    private readonly List<string[]> genericSales;
    private readonly List<string[]> ranking;
    private readonly List<string[]> otherMeasures;
    private readonly List<(string Kpi, List<string[]> Words)> kpis;

    public QueryWords(CatalogueContent content)
    {
        stopWords = content.StopWords.SelectMany(Split).ToHashSet(StringComparer.Ordinal);
        intents = [.. content.Intents.Intents.SelectMany(intent =>
            intent.Says.Select(phrase => (Split(phrase), intent.Means.SelectMany(Split).Distinct(StringComparer.Ordinal).ToArray())))];
        genericSales = [.. content.Intents.GenericSales.Select(Split)];
        ranking = [.. content.Intents.Ranking.Says.Select(Split)];
        otherMeasures = [.. content.Intents.Ranking.Unless.Select(Split)];
        kpis = [.. content.Intents.Kpis.Select(pair => (pair.Key, pair.Value.Words.Select(Split).ToList()))];
    }

    /// <summary>The words of an entry, without stop words.</summary>
    public IEnumerable<string> Of(string text) => Split(text).Where(word => !stopWords.Contains(word));

    /// <summary>The question is this phrase and nothing else but stop words, for example "mere dealer ki list dikhao".</summary>
    public bool IsJust(string[] question, string[] phrase)
    {
        var at = phrase.Length == 0 ? -1 : question.AsSpan().IndexOf(phrase);
        return at >= 0 && question.Where((word, i) => i < at || i >= at + phrase.Length).All(stopWords.Contains);
    }

    /// <summary>The words of a question, and those of the catalogue that they mean.</summary>
    public IReadOnlyList<string> Expand(string question)
    {
        var all = Split(question);
        var meant = intents.Where(intent => Has(all, intent.Says)).SelectMany(intent => intent.Means);
        return [.. all.Where(word => !stopWords.Contains(word)).Concat(meant).Distinct(StringComparer.Ordinal)];
    }

    /// <summary>
    /// The question is about sales but does not say which KPI it means, so the role decides. "The top dealers" is such a
    /// question too, even without a word for sales.
    /// </summary>
    public bool LeavesKpiOpen(string question)
    {
        var all = Split(question);
        return KpisIn(all).Count == 0
            && (genericSales.Exists(phrase => Has(all, phrase))
                || (ranking.Exists(phrase => Has(all, phrase)) && !otherMeasures.Exists(phrase => Has(all, phrase))));
    }

    /// <summary>The KPIs that the question names.</summary>
    public IReadOnlyList<string> KpisIn(string question) => KpisIn(Split(question));

    /// <summary>The words of a KPI, to add them to a question.</summary>
    public IEnumerable<string> WordsOf(string kpi) => kpis.Find(item => item.Kpi == kpi).Words is { Count: > 0 } words ? words[0] : [];

    private List<string> KpisIn(string[] words) => [.. kpis.Where(item => item.Words.Exists(phrase => Has(words, phrase))).Select(item => item.Kpi)];

    private static bool Has(string[] words, string[] phrase) => words.AsSpan().IndexOf(phrase) >= 0;

    /// <summary>Small letters, no signs, no plural. Devanagari keeps its vowel signs.</summary>
    public static string[] Split(string text)
    {
        var clean = new StringBuilder(text.Length);
        foreach (var rune in text.Normalize(NormalizationForm.FormKC).ToLowerInvariant().EnumerateRunes())
        {
            var keep = Rune.IsLetterOrDigit(rune) || Rune.GetUnicodeCategory(rune) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark;
            clean.Append(keep ? rune.ToString() : " ");
        }

        return [.. clean.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(Stem)];
    }

    private static string Stem(string word)
    {
        if (word.Length <= 3 || word[^1] != 's' || word.EndsWith("ss", StringComparison.Ordinal) || word.EndsWith("us", StringComparison.Ordinal))
        {
            return word;
        }

        return word.EndsWith("ches", StringComparison.Ordinal) || word.EndsWith("shes", StringComparison.Ordinal) || word.EndsWith("xes", StringComparison.Ordinal) ? word[..^2] : word[..^1];
    }
}
