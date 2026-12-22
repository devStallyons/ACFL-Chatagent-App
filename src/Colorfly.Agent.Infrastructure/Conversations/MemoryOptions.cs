using Colorfly.Agent.Core.AgentLoop;
using Colorfly.Agent.Core.Results;
using Microsoft.Extensions.Options;

namespace Colorfly.Agent.Infrastructure.Conversations;

/// <summary>Section <c>Memory</c> (E04 §7).</summary>
internal sealed class MemoryOptions
{
    public const string Section = "Memory";

    /// <summary>Input tokens of one model call.</summary>
    public int InputBudgetTokens { get; set; } = 30_000;

    /// <summary>Most turns the model gets word for word.</summary>
    public int HistoryTurns { get; set; } = 10;

    /// <summary>Part of the budget from which the history is summarised.</summary>
    public double SummaryTriggerRatio { get; set; } = 0.60;

    /// <summary>
    /// Turns without a summary from which they are summarised. Never more than <see cref="HistoryTurns"/> count, or some
    /// turns would be neither in the summary nor in the history.
    /// </summary>
    public int SummaryEveryTurns { get; set; } = 10;

    /// <summary>Newest turns that are not summarised.</summary>
    public int SummaryKeepVerbatimTurns { get; set; } = 4;

    public int SummaryMaxTokens { get; set; } = 1_500;

    public double CharsPerTokenLatin { get; set; } = 3.0;

    public double CharsPerTokenDevanagari { get; set; } = 1.5;
}

/// <summary>Section <c>Results</c> (E04 §7).</summary>
internal sealed class ResultOptions
{
    public const string Section = "Results";

    public int SampleRowsForModel { get; set; } = IResultStore.MaxSampleRows;

    public int ChunkRows { get; set; } = 1_000;

    /// <summary>Compressed size of one result. It is held in memory while it is stored.</summary>
    public int MaxCompressedBytes { get; set; } = 52_428_800;
}

/// <summary>
/// Section <c>Retention</c> (DR-0076, E04 §7). Files have theirs in <c>Files</c> (E09) and audio in <c>Voice</c> (E12).
/// </summary>
internal sealed class RetentionOptions
{
    public const string Section = "Retention";

    public int ResultDays { get; set; } = 7;

    /// <summary>A thread without activity for this long is purged (FR-CONV-009).</summary>
    public int ConversationDays { get; set; } = 365;

    /// <summary>Result sets per transaction of the purge; threads take a tenth of it, as each brings its messages.</summary>
    public int PurgeBatchSize { get; set; } = 5_000;

    /// <summary>How often the purge runs (E04: hourly).</summary>
    public int PurgeMinutes { get; set; } = 60;
}

/// <param name="loop">The limits of the agent loop; without them those of its defaults.</param>
internal sealed class MemoryOptionsValidator(IOptions<LoopOptions>? loop = null)
    : IValidateOptions<MemoryOptions>, IValidateOptions<ResultOptions>, IValidateOptions<RetentionOptions>
{
    public ValidateOptionsResult Validate(string? name, MemoryOptions options) => Result(
        Check("Memory:InputBudgetTokens", options.InputBudgetTokens, 10_000, 100_000),
        // A budget that one call may not take would end every run before the first call.
        AtMostPerCall(options.InputBudgetTokens),
        Check("Memory:HistoryTurns", options.HistoryTurns, 2, 20),
        Check("Memory:SummaryTriggerRatio", options.SummaryTriggerRatio, 0.3, 0.9),
        Check("Memory:SummaryEveryTurns", options.SummaryEveryTurns, 3, 50),
        Check("Memory:SummaryKeepVerbatimTurns", options.SummaryKeepVerbatimTurns, 0, 10),
        Check("Memory:SummaryMaxTokens", options.SummaryMaxTokens, 300, 4_000),
        Check("Memory:CharsPerTokenLatin", options.CharsPerTokenLatin, 1, 6),
        Check("Memory:CharsPerTokenDevanagari", options.CharsPerTokenDevanagari, 1, 6));

    public ValidateOptionsResult Validate(string? name, ResultOptions options) => Result(
        Check("Results:SampleRowsForModel", options.SampleRowsForModel, 0, IResultStore.MaxSampleRows),
        Check("Results:ChunkRows", options.ChunkRows, 100, 10_000),
        Check("Results:MaxCompressedBytes", options.MaxCompressedBytes, 1_048_576, 209_715_200));

    public ValidateOptionsResult Validate(string? name, RetentionOptions options) =>
        Result(
            Check("Retention:ResultDays", options.ResultDays, 1, 7), // DR-0076: not longer
            Check("Retention:ConversationDays", options.ConversationDays, 1, 365),
            Check("Retention:PurgeBatchSize", options.PurgeBatchSize, 10, 5_000),
            Check("Retention:PurgeMinutes", options.PurgeMinutes, 1, 1_440));

    private string? AtMostPerCall(int budget)
    {
        var perCall = (loop?.Value ?? new()).MaxInputTokensPerCall;
        return budget > perCall
            ? FormattableString.Invariant($"Memory:InputBudgetTokens must not be more than {LoopOptions.Section}:MaxInputTokensPerCall ({perCall}).")
            : null;
    }

    private static string? Check<T>(string setting, T value, T min, T max)
        where T : IComparable<T> =>
        value.CompareTo(min) < 0 || value.CompareTo(max) > 0 ? FormattableString.Invariant($"{setting} must be from {min} to {max}.") : null;

    private static ValidateOptionsResult Result(params string?[] errors) =>
        errors.OfType<string>().ToList() is { Count: > 0 } found ? ValidateOptionsResult.Fail(found) : ValidateOptionsResult.Success;
}
