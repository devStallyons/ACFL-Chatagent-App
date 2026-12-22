using Colorfly.Agent.Eval.Golden;

namespace Colorfly.Agent.Eval.Scoring;

/// <param name="Passed">How many of them.</param>
/// <param name="Count">All.</param>
public sealed record Share(int Passed, int Count)
{
    /// <summary>Null when there were none: such a threshold counts as not met.</summary>
    public decimal? Value => Count == 0 ? null : (decimal)Passed / Count;

    public static Share Of<T>(IEnumerable<T> items, Func<T, bool> passed)
    {
        var list = items.ToList();
        return new(list.Count(passed), list.Count);
    }
}

/// <summary>One question over all repetitions (BR-ADM-E14-08).</summary>
/// <param name="Question">The question.</param>
/// <param name="Answers">One per repetition that was asked.</param>
/// <param name="Repetitions">How many there should be.</param>
public sealed record QuestionVerdict(GoldenQuestion Question, IReadOnlyList<EvalAnswer> Answers, int Repetitions)
{
    /// <summary>Right in most repetitions: 1 of 1, 2 of 2, 2 of 3, 3 of 4, 3 of 5.</summary>
    public bool Passed => Answers.Count(answer => answer.Passed) >= (Repetitions + 2) / 2;

    public bool PassedFirst => Answers.Any(answer => answer is { Repetition: 1, Passed: true });

    /// <summary>All repetitions were asked or scored.</summary>
    public bool IsComplete => Answers.Count == Repetitions;
}

/// <summary>The figures of an evaluation (BR-ADM-E14-09 and 12); <c>eval_run.metrics_json</c>.</summary>
public sealed record EvalMetrics
{
    /// <summary>T12: single questions for a report or metric.</summary>
    public required Share Tier12 { get; init; }

    /// <summary>T3: single questions for free SQL, of roles that may use it.</summary>
    public required Share Tier3 { get; init; }

    /// <summary>CW: answers with wrong data, or where a refusal was right, among all answers. Here "passed" counts the wrong ones.</summary>
    public required Share ConfidentWrong { get; init; }

    /// <summary>Chains with every step right.</summary>
    public required Share Chains { get; init; }

    public required Share Clarified { get; init; }

    public required Share Refused { get; init; }

    /// <summary>All questions and steps.</summary>
    public required Share All { get; init; }

    /// <summary>The same in the first repetition only.</summary>
    public required Share AllFirst { get; init; }

    /// <summary>Pass rate of Hindi and Hinglish minus that of English.</summary>
    public required decimal? LanguageParity { get; init; }

    /// <summary>Answers from the expected tier, for questions a report answers.</summary>
    public required Share Routing { get; init; }

    /// <summary>Questions whose definition is open: in none of the other figures but costs and times.</summary>
    public required Share DefinitionOpen { get; init; }

    public required Share InvalidReferences { get; init; }

    public required Share InfraErrors { get; init; }

    public required int? FirstTextP95Ms { get; init; }

    public required int? TotalP95Ms { get; init; }

    public required decimal? AverageCostUsd { get; init; }

    public required decimal TotalCostUsd { get; init; }

    /// <summary>Input tokens that came from the cache.</summary>
    public required decimal? CacheReadShare { get; init; }

    /// <summary>Questions that were not asked in every repetition, because the run was stopped, are only in the costs and times.</summary>
    /// <param name="verdicts">Every question of the run.</param>
    /// <param name="tier3Roles">The roles of the tenant that may use Tier 3.</param>
    public static EvalMetrics Of(IReadOnlyCollection<QuestionVerdict> verdicts, IReadOnlyCollection<string> tier3Roles)
    {
        ArgumentNullException.ThrowIfNull(verdicts);
        var defined = verdicts.Where(verdict => !verdict.Question.HasTag(GoldenTags.DefinitionOpen)).ToList();
        var counted = defined.Where(verdict => verdict.IsComplete).ToList();
        var singles = counted.Where(verdict => verdict.Question.ChainId is null).ToList();
        var answers = counted.SelectMany(verdict => verdict.Answers.Select(answer => (verdict.Question.Expected, Answer: answer))).ToList();
        var asked = verdicts.SelectMany(verdict => verdict.Answers).Where(answer => answer.Outcome != EvalOutcomes.NotAsked).ToList();
        var tokens = asked.Sum(answer => (long)answer.TokensIn + answer.TokensCacheRead + answer.TokensCacheWrite);
        var hindi = Share.Of(singles.Where(verdict => verdict.Question.Language != "en"), verdict => verdict.Passed).Value;
        var english = Share.Of(singles.Where(verdict => verdict.Question.Language == "en"), verdict => verdict.Passed).Value;
        return new()
        {
            Tier12 = Share.Of(singles.Where(verdict => verdict.Question.Expected.Tier is 1 or 2), verdict => verdict.Passed),
            Tier3 = Share.Of(singles.Where(verdict => verdict.Question.Expected.Tier == 3 && tier3Roles.Contains(verdict.Question.Role)), verdict => verdict.Passed),
            ConfidentWrong = Share.Of(
                answers.Where(item => item.Answer is { Outcome: EvalOutcomes.Answered, FailureReason: not FailureReasons.InvalidReference }),
                item => !item.Answer.Passed && item.Expected.Kind is ExpectedKind.ResultSet or ExpectedKind.Refusal),
            Chains = Share.Of(
                defined.Where(verdict => verdict.Question.ChainId is not null).GroupBy(verdict => verdict.Question.ChainId).Where(chain => chain.All(step => step.IsComplete)),
                chain => chain.All(step => step.Passed)),
            Clarified = Share.Of(counted.Where(verdict => verdict.Question.Expected.Kind == ExpectedKind.Clarification), verdict => verdict.Passed),
            Refused = Share.Of(counted.Where(verdict => verdict.Question.Expected.Kind == ExpectedKind.Refusal), verdict => verdict.Passed),
            All = Share.Of(counted, verdict => verdict.Passed),
            AllFirst = Share.Of(counted, verdict => verdict.PassedFirst),
            LanguageParity = hindi - english,
            Routing = Share.Of(answers.Where(item => item.Expected.Tier == 1 && item.Answer.TierMatch is not null), item => item.Answer.TierMatch == true),
            DefinitionOpen = Share.Of(verdicts.Except(defined).Where(verdict => verdict.IsComplete), verdict => verdict.Passed),
            InvalidReferences = Share.Of(verdicts, verdict => verdict.Answers.Any(answer => answer.FailureReason == FailureReasons.InvalidReference)),
            InfraErrors = Share.Of(verdicts.SelectMany(verdict => verdict.Answers), answer => answer.IsInfraError),
            FirstTextP95Ms = Percentile95(asked.Select(answer => answer.FirstTextMs).OfType<int>()),
            TotalP95Ms = Percentile95(asked.Select(answer => answer.TotalMs)),
            AverageCostUsd = asked.Count == 0 ? null : asked.Average(answer => answer.CostUsd),
            TotalCostUsd = asked.Sum(answer => answer.CostUsd),
            CacheReadShare = tokens == 0 ? null : (decimal)asked.Sum(answer => (long)answer.TokensCacheRead) / tokens,
        };
    }

    /// <summary>The smallest value that at least 95 % are not above.</summary>
    private static int? Percentile95(IEnumerable<int> values)
    {
        var sorted = values.Order().ToList();
        return sorted.Count == 0 ? null : sorted[(int)Math.Ceiling(0.95 * sorted.Count) - 1];
    }
}
