using Colorfly.Agent.Api.Hosting;
using Colorfly.Agent.Core.Cost;
using Colorfly.Agent.Core.Language;

namespace Colorfly.Agent.Api.Chat;

/// <summary>Stores the prices and adds up missing usage days after the start, and checks the day before at 01:00 in India (E13 §8.1).</summary>
internal sealed partial class UsageMaintenance(InstanceStartup startup, IUsageReconciler reconciler, TimeProvider time, ILogger<UsageMaintenance> logger)
    : BackgroundService
{
    private static readonly TimeSpan RetryPause = TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await startup.Completed.WaitAsync(stoppingToken); // before that the tables may be missing
            await RepeatAsync("start", reconciler.PrepareAsync, stoppingToken);
            while (true)
            {
                var now = time.GetUtcNow();
                var next = IndiaTime.StartOf(IndiaTime.DateOf(now)).AddHours(1);
                await Task.Delay((next > now ? next : next.AddDays(1)) - now, time, stoppingToken);
                await RepeatAsync("nightly check", reconciler.ReconcileAsync, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // The host stops.
        }
    }

    // An exception that leaves ExecuteAsync would stop the whole host.
    private async Task RepeatAsync(string job, Func<CancellationToken, Task> work, CancellationToken ct)
    {
        while (true)
        {
            try
            {
                await work(ct);
                return;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                LogFailed(job, ex.GetType().Name);
            }

            await Task.Delay(RetryPause, time, ct);
        }
    }

    [LoggerMessage(EventId = 13007, EventName = "cost.maintenance_failed", Level = LogLevel.Warning, Message = "Adding up the usage ({job}) failed and is tried again: {error}")]
    private partial void LogFailed(string job, string error);
}
