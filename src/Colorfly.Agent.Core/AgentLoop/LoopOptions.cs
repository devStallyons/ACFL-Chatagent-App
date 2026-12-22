namespace Colorfly.Agent.Core.AgentLoop;

/// <summary>Settings <c>Agent:Loop</c> (E05 §7.1). The upper bounds are hard limits: no setting can go beyond them.</summary>
public sealed class LoopOptions
{
    public const string Section = "Agent:Loop";

    /// <summary>Model calls of one run, with a second attempt after a failed number check (BR-AGT-003).</summary>
    public int MaxIterations { get; set; } = 6;

    public int MaxToolCalls { get; set; } = 12;

    /// <summary>Tool calls of one step.</summary>
    public int MaxParallel { get; set; } = 4;

    /// <summary>Counted from the start of the run.</summary>
    public int RunDeadlineSeconds { get; set; } = 120;

    /// <summary>Estimated before each call.</summary>
    public int MaxInputTokensPerCall { get; set; } = 30_000;

    /// <summary>All calls of a run together.</summary>
    public int MaxInputTokensPerRun { get; set; } = 150_000;

    /// <summary>The first setting that is out of range, as a message that names it, or null.</summary>
    public string? FindProblem() =>
        Range("MaxIterations", MaxIterations, 1, 6)
        ?? Range("MaxToolCalls", MaxToolCalls, 1, 12)
        ?? Range("MaxParallel", MaxParallel, 1, 4)
        ?? Range("RunDeadlineSeconds", RunDeadlineSeconds, 30, 300)
        ?? Range("MaxInputTokensPerCall", MaxInputTokensPerCall, 1_000, 30_000)
        ?? Range("MaxInputTokensPerRun", MaxInputTokensPerRun, 1_000, 150_000);

    private static string? Range(string name, int value, int min, int max) =>
        value >= min && value <= max ? null : $"{Section}:{name} must be between {min} and {max}.";
}

/// <summary>Settings <c>Agent:Interpretation</c>.</summary>
public sealed class InterpretationOptions
{
    public const string Section = "Agent:Interpretation";

    /// <summary>Data older than this many days gives a warning.</summary>
    public int StaleAfterDays { get; set; } = 7;

    public string? FindProblem() => StaleAfterDays is >= 1 and <= 90 ? null : $"{Section}:StaleAfterDays must be between 1 and 90.";
}
