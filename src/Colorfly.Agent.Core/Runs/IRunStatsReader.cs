namespace Colorfly.Agent.Core.Runs;

/// <summary>What a run has used so far, for <c>colorfly.runStats</c> (E03 §5.5.9).</summary>
public interface IRunStatsReader
{
    /// <summary>Model calls by the same rule as the audit record (E13), and the time of the tenant queries.</summary>
    /// <exception cref="RunStoreException">The agent database cannot be used.</exception>
    Task<RunStats> ReadAsync(Guid tenantId, RunId runId, CancellationToken ct);
}

/// <param name="LlmCalls">Model calls of the run.</param>
/// <param name="TokensIn">Input tokens without the cache.</param>
/// <param name="TokensCacheRead">Tokens read from the cache.</param>
/// <param name="TokensCacheWrite">Tokens written to the cache.</param>
/// <param name="TokensOut">Output tokens.</param>
/// <param name="CostUsd">US dollars.</param>
/// <param name="QueryMs">Sum of the durations of the tenant queries.</param>
public sealed record RunStats(int LlmCalls, long TokensIn, long TokensCacheRead, long TokensCacheWrite, long TokensOut, decimal CostUsd, long QueryMs);
