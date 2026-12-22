using Colorfly.Agent.Eval.Scoring;

namespace Colorfly.Agent.Eval;

/// <summary>Settings <c>Eval</c> (E14 §7.1).</summary>
public sealed class EvalOptions
{
    public const string Section = "Eval";

    /// <summary>The fewest repetitions of a gate: a question passes on most of them, 2 of 3 (BR-ADM-E14-08).</summary>
    public const int MinGateRepetitions = 3;

    /// <summary>Questions at the same time. The steps of a chain always come one after the other.</summary>
    public int Concurrency { get; set; } = 4;

    public int DefaultRepetitions { get; set; } = 1;

    /// <summary>At least <see cref="MinGateRepetitions"/>.</summary>
    public int GateRepetitions { get; set; } = MinGateRepetitions;

    public GateThresholds Gate { get; set; } = new();

    /// <summary>Relative, for questions that name none.</summary>
    public decimal NumericTolerance { get; set; } = ResultSetComparer.DefaultTolerance;

    /// <summary>Null takes <c>/data/reports</c>, and in Development <c>.local/eval-reports</c> in the data folder.</summary>
    public string? ReportDir { get; set; }

    /// <summary>How long to wait before a question is asked once more after <c>LLM_UNAVAILABLE</c>.</summary>
    public int RetrySeconds { get; set; } = 30;

    public string? FindProblem() =>
        Concurrency is < 1 or > 8 ? "Eval:Concurrency must be between 1 and 8."
        : DefaultRepetitions is < 1 or > 5 ? "Eval:DefaultRepetitions must be between 1 and 5."
        : GateRepetitions is < MinGateRepetitions or > 5 ? "Eval:GateRepetitions must be between 3 and 5: a gate passes a question on 2 of 3 repetitions."
        : RetrySeconds is < 0 or > 300 ? "Eval:RetrySeconds must be between 0 and 300."
        : NumericTolerance is < 0 or > 1 || !Gate.IsValid() ? "The shares of Eval must be between 0 and 1, and Eval:Gate:AllowRegressions not negative."
        : null;
}

/// <summary>What a release needs (BR-ADM-E14-11). Every report prints the values that were used.</summary>
public sealed record GateThresholds
{
    public decimal Tier12Min { get; set; } = 0.95m;

    public decimal Tier3Min { get; set; } = 0.80m;

    public decimal ConfidentWrongMax { get; set; } = 0.02m;

    public decimal ChainPassMin { get; set; } = 1.00m;

    public int AllowRegressions { get; set; }

    /// <summary>More infrastructure errors than this end the run without a decision.</summary>
    public decimal MaxInfraErrorShare { get; set; } = 0.10m;

    public bool IsValid() => AllowRegressions >= 0
        && new[] { Tier12Min, Tier3Min, ConfidentWrongMax, ChainPassMin, MaxInfraErrorShare }.All(share => share is >= 0 and <= 1);
}
