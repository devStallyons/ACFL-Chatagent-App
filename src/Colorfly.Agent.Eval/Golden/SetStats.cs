using System.Globalization;

namespace Colorfly.Agent.Eval.Golden;

/// <summary>What a set is made of (NFR-ACC-002). Single questions and the steps of chains are counted apart.</summary>
/// <param name="Questions">Single questions.</param>
/// <param name="Chains">Follow-up chains.</param>
/// <param name="ChainSteps">Questions in the chains.</param>
/// <param name="HindiOrHinglish">Single questions in Hindi or Hinglish.</param>
/// <param name="Ambiguous">Single questions with the tag <c>ambiguous</c>.</param>
/// <param name="OutOfScope">Single questions with the tag <c>out_of_scope</c>.</param>
public sealed record SetStats(int Questions, int Chains, int ChainSteps, int HindiOrHinglish, int Ambiguous, int OutOfScope)
{
    // What a release gate needs (BR-ADM-E14-11).
    public const int MinQuestions = 150;
    public const decimal MinHindiShare = 0.30m;
    public const int MinChains = 20;
    public const int MinAmbiguous = 10;
    public const int MinOutOfScope = 20;

    public required IReadOnlyDictionary<string, int> ByLanguage { get; init; }

    /// <summary>By expected tier; <c>none</c> for questions that should show no data.</summary>
    public required IReadOnlyDictionary<string, int> ByTier { get; init; }

    public required IReadOnlyDictionary<string, int> ByRole { get; init; }

    public required IReadOnlyDictionary<string, int> ByTag { get; init; }

    public decimal HindiShare => Questions == 0 ? 0 : (decimal)HindiOrHinglish / Questions;

    /// <summary>What is missing for a release gate, for example <c>questions 23 &lt; 150</c>; empty when it is complete.</summary>
    public IReadOnlyList<string> FindShortfalls()
    {
        (bool Enough, string Text)[] checks =
        [
            Count("questions", Questions, MinQuestions),
            (HindiShare >= MinHindiShare, string.Create(CultureInfo.InvariantCulture, $"hindi+hinglish {100 * HindiShare:0.0}% < {100 * MinHindiShare:0}%")),
            Count("chains", Chains, MinChains),
            Count("ambiguous", Ambiguous, MinAmbiguous),
            Count("out_of_scope", OutOfScope, MinOutOfScope),
        ];
        return [.. checks.Where(check => !check.Enough).Select(check => check.Text)];

        static (bool, string) Count(string name, int actual, int required) =>
            (actual >= required, string.Create(CultureInfo.InvariantCulture, $"{name} {actual} < {required}"));
    }

    public static SetStats Of(IReadOnlyCollection<GoldenQuestion> questions)
    {
        ArgumentNullException.ThrowIfNull(questions);
        var singles = questions.Where(question => question.ChainId is null).ToList();
        return new(
            singles.Count,
            questions.Where(question => question.ChainId is not null).Select(question => question.ChainId).Distinct().Count(),
            questions.Count - singles.Count,
            singles.Count(question => question.Language is "hi" or "hinglish"),
            singles.Count(question => question.HasTag(GoldenTags.Ambiguous)),
            singles.Count(question => question.HasTag(GoldenTags.OutOfScope)))
        {
            ByLanguage = CountBy(questions, question => [question.Language]),
            ByTier = CountBy(questions, question => [question.Expected.Tier?.ToString(CultureInfo.InvariantCulture) ?? "none"]),
            ByRole = CountBy(questions, question => [question.Role]),
            ByTag = CountBy(questions, question => question.Tags),
        };
    }

    private static SortedDictionary<string, int> CountBy(IEnumerable<GoldenQuestion> questions, Func<GoldenQuestion, IEnumerable<string>> keys) =>
        new(questions.SelectMany(keys).GroupBy(key => key).ToDictionary(group => group.Key, group => group.Count()), StringComparer.Ordinal);
}
