using Colorfly.Agent.Core.Cost;
using Colorfly.Agent.Core.Jobs;
using Colorfly.Agent.Core.Language;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Colorfly.Agent.Infrastructure.Cost;

/// <summary>Prices and usage days that no run takes care of (BR-AUD-E13-15).</summary>
internal sealed partial class UsageReconciler(UsageStore store, IOptions<CostOptions> options, TimeProvider time, ILogger<UsageReconciler> logger)
    : IUsageReconciler
{
    /// <summary>A day that changes by more than this part was not added up correctly.</summary>
    private const decimal Tolerance = 0.001m;

    public async Task PrepareAsync(CancellationToken ct)
    {
        foreach (var price in await store.AddPricesAsync([.. options.Value.Prices.Select(price => price.ToPrice())], ct))
        {
            LogPriceDiffers(price.ModelId, price.Route, price.EffectiveFrom);
        }

        var days = await store.FindDaysAsync(SystemJob.UsageRollup, Today().AddDays(-1), older: true, ct);
        foreach (var (tenantId, day) in days)
        {
            await store.UpdateDayAsync(tenantId, day, time.GetUtcNow(), ct);
        }

        LogPrepared(days.Count);
    }

    /// <summary>The day before is recomputed; its cost is replaced only when it is off by more than 0.1 % (BR-AUD-E13-15).</summary>
    public async Task ReconcileAsync(CancellationToken ct)
    {
        var yesterday = Today().AddDays(-1);
        foreach (var (tenantId, day) in await store.FindDaysAsync(SystemJob.UsageRollup, yesterday, older: false, ct))
        {
            var (before, after) = await store.UpdateDayAsync(tenantId, day, time.GetUtcNow(), ct, day == yesterday ? Tolerance : null);
            if (day == yesterday && Math.Abs((before ?? 0) - after) > Tolerance * after)
            {
                LogMismatch(tenantId, day, before ?? 0, after);
            }
        }
    }

    private DateOnly Today() => IndiaTime.DateOf(time.GetUtcNow());

    [LoggerMessage(EventId = 13004, EventName = "cost.price_differs", Level = LogLevel.Warning, Message = "Cost:Prices differs from the stored price of {model} on {route} from {day}, which stays: add a price with a later date instead")]
    private partial void LogPriceDiffers(string model, string route, DateOnly day);

    [LoggerMessage(EventId = 13005, EventName = "cost.ready", Level = LogLevel.Information, Message = "The prices are stored and {days} usage days were added up")]
    private partial void LogPrepared(int days);

    [LoggerMessage(EventId = 13006, EventName = "cost.usage_mismatch", Level = LogLevel.Warning, Message = "The usage of tenant {tenantId} on {day} was {before} USD and is now {after} USD")]
    private partial void LogMismatch(Guid tenantId, DateOnly day, decimal before, decimal after);
}
