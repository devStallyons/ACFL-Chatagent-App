namespace Colorfly.Agent.Core.Cost;

/// <summary>What the model calls of a tenant used and cost on one day in India; a row of <c>app.usage_daily</c> (E13 §6).</summary>
/// <param name="Date">The day.</param>
/// <param name="Runs">Runs that started on the day and have ended, however they ended.</param>
/// <param name="LlmCalls">Model calls, with those for summaries.</param>
/// <param name="TokensIn">Input tokens without those of the cache.</param>
/// <param name="TokensCacheRead">Input tokens read from the cache.</param>
/// <param name="TokensCacheWrite">Input tokens written to the cache.</param>
/// <param name="TokensOut">Output tokens.</param>
/// <param name="CostUsd">Sum of the cost of the calls.</param>
public sealed record UsageDay(
    DateOnly Date, int Runs, int LlmCalls, long TokensIn, long TokensCacheRead, long TokensCacheWrite, long TokensOut, decimal CostUsd)
{
    /// <summary>Runs of evaluations (E14). They, their calls and their cost are in none of the other numbers.</summary>
    public int EvalRuns { get; init; }

    public int EvalLlmCalls { get; init; }

    public decimal EvalCostUsd { get; init; }
}

/// <summary>The usage of one month with its budget.</summary>
/// <param name="Month">The month, as <c>yyyy-MM</c>.</param>
/// <param name="SpentUsd">Cost of the month so far.</param>
/// <param name="BudgetUsd">The current budget.</param>
/// <param name="Days">The days with usage, in order.</param>
public sealed record UsageMonth(string Month, decimal SpentUsd, decimal BudgetUsd, IReadOnlyList<UsageDay> Days);

/// <summary>A row of <c>app.price</c>: USD for a million tokens, from a day in India on (BR-AUD-E13-13).</summary>
/// <param name="RegionalPremium">Added to the sum, 0.10 for 10 %.</param>
/// <param name="SourceRef">Where the price was read, and when.</param>
public sealed record ModelPrice(
    string ModelId,
    string Route,
    DateOnly EffectiveFrom,
    decimal InputPerMTok,
    decimal CacheWritePerMTok,
    decimal CacheReadPerMTok,
    decimal OutputPerMTok,
    decimal RegionalPremium,
    string SourceRef);

/// <summary>Keeps <c>app.usage_daily</c> up to date and reports the budget thresholds.</summary>
public interface IUsageRecorder
{
    /// <summary>
    /// Adds up the day on which the work began, and today. For the end of a run and of every other work with model calls,
    /// also when it failed or was cancelled. Never throws: the nightly reconciliation finds what is missing.
    /// </summary>
    Task RecordAsync(Guid tenantId, DateTimeOffset startedAt, CancellationToken ct);
}

/// <summary>Reads usage and prices for the administration.</summary>
public interface IUsageReport
{
    /// <exception cref="Runs.RunStoreException">The agent database cannot be used.</exception>
    Task<UsageMonth> ReadMonthAsync(Guid tenantId, BillingMonth month, decimal budgetUsd, CancellationToken ct);

    /// <exception cref="Runs.RunStoreException">The agent database cannot be used.</exception>
    Task<IReadOnlyList<ModelPrice>> ReadPricesAsync(CancellationToken ct);
}

/// <summary>Prices and usage days that no run takes care of.</summary>
public interface IUsageReconciler
{
    /// <summary>When the service starts: stores the configured prices and adds up the days that are missing or may be incomplete.</summary>
    /// <exception cref="Runs.RunStoreException">The agent database cannot be used.</exception>
    Task PrepareAsync(CancellationToken ct);

    /// <summary>Every night: adds up the day before again; a cost that is off by more than 0.1 % is replaced and logged.</summary>
    /// <exception cref="Runs.RunStoreException">The agent database cannot be used.</exception>
    Task ReconcileAsync(CancellationToken ct);
}
