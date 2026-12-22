using System.Collections.Concurrent;
using Colorfly.Agent.Core.Audit;
using Colorfly.Agent.Core.Cost;
using Colorfly.Agent.Core.Language;
using Colorfly.Agent.Core.Runs;
using Colorfly.Agent.Core.Runs.Events;
using Colorfly.Agent.Core.Tenancy;
using Microsoft.Extensions.Logging;

namespace Colorfly.Agent.Infrastructure.Cost;

/// <param name="Month">The current month in India.</param>
/// <param name="SpentUsd">Cost of the month so far.</param>
/// <param name="BudgetUsd">The budget of the tenant.</param>
internal sealed record BudgetStatus(BillingMonth Month, decimal SpentUsd, decimal BudgetUsd)
{
    /// <summary>A budget of 0 is always used up.</summary>
    public decimal Ratio => BudgetUsd > 0 ? SpentUsd / BudgetUsd : 1;
}

/// <summary>
/// Compares what a tenant has spent in the month with its budget (BR-AUD-E13-16 to -19). The sum is read for every check,
/// so all instances agree, and a new month or a higher budget needs no reset.
/// </summary>
internal sealed partial class BudgetMonitor(
    UsageStore store, ITenantRegistry registry, IAuditLog audit, CostMetrics metrics, TimeProvider time, ILogger<BudgetMonitor> logger) : IUsageRecorder
{
    private static readonly (int Level, decimal Ratio)[] Thresholds = [(80, 0.80m), (100, 1.00m)];

    // Saves a statement per run once a threshold has been reported. The database decides.
    private readonly ConcurrentDictionary<(Guid TenantId, int Level), BillingMonth> reported = new();

    /// <exception cref="RunStoreException">The agent database cannot be used.</exception>
    public async Task<BudgetStatus> CheckAsync(Guid tenantId, CancellationToken ct)
    {
        var settings = registry.TryGetById(tenantId, out var entry) ? entry.Settings : TenantSettings.Default;
        var month = BillingMonth.Of(time.GetUtcNow());
        var status = new BudgetStatus(month, await store.ReadSpentAsync(tenantId, month, ct), settings.Budget.MonthlyUsd);
        metrics.BudgetUsed(tenantId, status.Ratio);
        foreach (var (level, ratio) in Thresholds)
        {
            if (status.Ratio >= ratio && !(reported.TryGetValue((tenantId, level), out var last) && last == month))
            {
                await ReportAsync(tenantId, status, level, ct);
            }
        }

        return status;
    }

    public async Task RecordAsync(Guid tenantId, DateTimeOffset startedAt, CancellationToken ct)
    {
        try
        {
            var now = time.GetUtcNow();
            foreach (var day in new[] { IndiaTime.DateOf(startedAt), IndiaTime.DateOf(now) }.Distinct())
            {
                await store.UpdateDayAsync(tenantId, day, now, ct);
            }

            await CheckAsync(tenantId, ct);
        }
        catch (Exception ex)
        {
            LogNotRecorded(tenantId, ex.GetType().Name);
        }
    }

    private async Task ReportAsync(Guid tenantId, BudgetStatus status, int level, CancellationToken ct)
    {
        if (await store.ClaimThresholdAsync(tenantId, status.Month, level, time.GetUtcNow(), ct))
        {
            LogThreshold(tenantId, level, status.Month.ToString(), status.SpentUsd, status.BudgetUsd);
            try
            {
                await audit.WriteEventAsync(
                    new("budget_threshold", "system", AuditOutcome.Succeeded)
                    {
                        TenantId = tenantId,
                        Payload = new Dictionary<string, object?>
                        {
                            ["level"] = level,
                            ["month"] = status.Month.ToString(),
                            ["spentUsd"] = status.SpentUsd,
                            ["budgetUsd"] = status.BudgetUsd,
                            ["ratio"] = decimal.Round(status.Ratio, 4),
                        },
                    },
                    CancellationToken.None);
            }
            catch (AuditWriteException ex)
            {
                LogNotAudited(level, tenantId, ex.Message);
                await store.ReleaseThresholdAsync(tenantId, status.Month, level, CancellationToken.None);
                return;
            }
        }

        reported[(tenantId, level)] = status.Month;
    }

    [LoggerMessage(EventId = 13001, EventName = "cost.budget_threshold", Level = LogLevel.Warning, Message = "Tenant {tenantId} has used {level} % of its budget for {month}: {spentUsd} of {budgetUsd} USD")]
    private partial void LogThreshold(Guid tenantId, int level, string month, decimal spentUsd, decimal budgetUsd);

    [LoggerMessage(EventId = 13002, EventName = "cost.threshold_not_audited", Level = LogLevel.Error, Message = "The audit event for {level} % of the budget of tenant {tenantId} was not stored: {error}")]
    private partial void LogNotAudited(int level, Guid tenantId, string error);

    [LoggerMessage(EventId = 13003, EventName = "cost.usage_not_recorded", Level = LogLevel.Error, Message = "The usage of tenant {tenantId} was not added up: {error}")]
    private partial void LogNotRecorded(Guid tenantId, string error);
}

/// <summary>
/// Ends a new run of a tenant that has used up its budget, before any model call (BR-AUD-E13-17). Above 80 % it leaves a
/// <c>BUDGET_WARNING</c> for the senior roles, once per user and day in India (E13 §3.3, 2a [ASSUMPTION]).
/// </summary>
internal sealed class BudgetPrecondition(BudgetMonitor monitor, TimeProvider time) : IRunPrecondition
{
    /// <summary>The roles that see the warning (E13 §2 [ASSUMPTION]): the administrator and the senior sales hierarchy.</summary>
    private static readonly HashSet<string> WarnedRoles = new(["ADMIN", "SH", "BM", "ZM", "ZSM"], StringComparer.Ordinal);

    private const decimal WarnRatio = 0.80m;

    private const string WarningText = "Over 80 % of this month's budget for the assistant is used. When it is used up, new questions stop until next month or until the budget is raised.";

    // The day in India on which each user last saw the warning. Per instance: with two instances a user may see it twice.
    private readonly ConcurrentDictionary<(Guid TenantId, string UserId), DateOnly> warned = new();

    public async Task CheckAsync(RunContext run, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(run);
        if (run.IsEval)
        {
            return; // its cost is not in the sum either (BR-ADM-E14-13)
        }

        BudgetStatus status;
        try
        {
            status = await monitor.CheckAsync(run.Caller.TenantId, ct);
        }
        catch (RunStoreException ex)
        {
            // An unknown sum could be above the budget, and the answer could not be stored either.
            throw new RunFailedException(RunErrorCode.Internal, $"The budget cannot be checked. {ex.Message}");
        }

        if (status.Ratio >= 1)
        {
            throw new RunFailedException(
                RunErrorCode.BudgetExceeded, FormattableString.Invariant($"{status.SpentUsd} of {status.BudgetUsd} USD are used in {status.Month}."));
        }

        if (status.Ratio >= WarnRatio && WarnedRoles.Contains(run.Caller.Role) && FirstToday(run.Caller.TenantId, run.Caller.UserId))
        {
            run.ClosingNotices.Enqueue(new NoticePart(NoticeLevel.Warning, NoticeCode.BudgetWarning, WarningText));
        }
    }

    private bool FirstToday(Guid tenantId, string userId)
    {
        var today = IndiaTime.DateOf(time.GetUtcNow());
        while (true)
        {
            if (warned.TryGetValue((tenantId, userId), out var last))
            {
                if (last == today)
                {
                    return false;
                }

                if (warned.TryUpdate((tenantId, userId), today, last))
                {
                    return true;
                }
            }
            else if (warned.TryAdd((tenantId, userId), today))
            {
                return true;
            }
        }
    }
}
