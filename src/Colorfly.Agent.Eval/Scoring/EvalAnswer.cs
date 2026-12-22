namespace Colorfly.Agent.Eval.Scoring;

/// <summary>What became of one question in one repetition; a row of <c>app.eval_result</c>.</summary>
/// <param name="QuestionId">Id of the question or chain step.</param>
/// <param name="Repetition">From 1.</param>
/// <param name="Outcome">One of <see cref="EvalOutcomes"/>.</param>
public sealed record EvalAnswer(string QuestionId, int Repetition, string Outcome)
{
    public string? ErrorCode { get; init; }

    /// <summary>The model, the tenant database or the agent database was not there: it says nothing about the agent.</summary>
    public bool IsInfraError { get; init; }

    public int? ActualTier { get; init; }

    /// <summary>Null when no tier was expected or nothing was answered.</summary>
    public bool? TierMatch { get; init; }

    public bool Passed { get; init; }

    /// <summary>One of <see cref="FailureReasons"/>; null when it passed.</summary>
    public string? FailureReason { get; init; }

    /// <summary>Counts and masked keys, never a whole value.</summary>
    public string? Difference { get; init; }

    public int TokensIn { get; init; }

    public int TokensCacheRead { get; init; }

    public int TokensCacheWrite { get; init; }

    public int TokensOut { get; init; }

    public decimal CostUsd { get; init; }

    public int? FirstTextMs { get; init; }

    public int TotalMs { get; init; }

    /// <summary>For the audit record and the stored result.</summary>
    public string? RunId { get; init; }
}

/// <summary>The outcomes of a run (DR-0097), and two that only an evaluation has.</summary>
public static class EvalOutcomes
{
    public const string Answered = "answered";
    public const string Clarified = "clarified";
    public const string Refused = "refused";
    public const string Proposed = "proposed";
    public const string Error = "error";

    /// <summary>The expected result could not be read, so the model was not asked.</summary>
    public const string NotAsked = "not_asked";
}
