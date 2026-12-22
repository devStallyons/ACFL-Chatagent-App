using Colorfly.Agent.Api.Hosting;
using Colorfly.Agent.Core.Audit;
using Colorfly.Agent.Core.Cost;
using Colorfly.Agent.Core.Jobs;
using Colorfly.Agent.Core.Runs;
using Microsoft.Extensions.Options;

namespace Colorfly.Agent.Api.Chat;

/// <summary>
/// Notes that this instance is alive, and ends the runs of instances that are not (E03 §8.2): a run left running by a
/// crash would block its thread for ever.
/// </summary>
internal sealed partial class RunMaintenance(
    InstanceStartup startup,
    IRunStore store,
    RunRecorder recorder,
    IUsageRecorder usage,
    RunRegistry runs,
    InstanceName instance,
    IOptions<ChatApiOptions> options,
    TimeProvider time,
    ILogger<RunMaintenance> logger) : BackgroundService
{
    private static readonly TimeSpan BeatInterval = TimeSpan.FromSeconds(20); // well below the shortest OrphanRunMinutes
    private static readonly TimeSpan SweepInterval = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan FinishTime = TimeSpan.FromSeconds(10); // usage and audit record of one ended run

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await startup.Completed.WaitAsync(stoppingToken); // before that the tables may be missing
            long? lastSweep = null;
            while (true)
            {
                if (await TryAsync("heartbeat", BeatAsync, stoppingToken)
                    && (lastSweep is not { } last || time.GetElapsedTime(last) >= SweepInterval)
                    && await TryAsync("orphan sweep", SweepAsync, stoppingToken))
                {
                    lastSweep = time.GetTimestamp();
                }

                await Task.Delay(BeatInterval, time, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // The host stops.
        }
    }

    private Task BeatAsync(CancellationToken ct) => store.BeatAsync(instance.Value, ct);

    private async Task SweepAsync(CancellationToken ct)
    {
        var before = time.GetUtcNow() - TimeSpan.FromMinutes(options.Value.OrphanRunMinutes);
        foreach (var run in await store.GetOrphanCandidatesAsync(SystemJob.OrphanSweep, instance.Value, before, ct))
        {
            // A run of this instance is only lost when its end could not be stored.
            var now = time.GetUtcNow();
            if (runs.Contains(run.RunId) || !await store.EndOrphanAsync(SystemJob.OrphanSweep, run.RunId, now, ct))
            {
                continue;
            }

            LogOrphan(run.RunId, run.InstanceId);

            // The run is ended now and no later sweep finds it again: a stop of the host must not lose its usage and
            // audit record, so they get their own time limit instead of the stopping token.
            using var finish = new CancellationTokenSource(FinishTime, time);
            await usage.RecordAsync(run.TenantId, run.StartedAt, finish.Token);
            await recorder.WriteOrphanAsync(run, now, finish.Token);
        }
    }

    // An exception that leaves ExecuteAsync would stop the whole host.
    private async Task<bool> TryAsync(string job, Func<CancellationToken, Task> work, CancellationToken ct)
    {
        try
        {
            await work(ct);
            return true;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            LogFailed(job, ex.GetType().Name);
            return false;
        }
    }

    [LoggerMessage(EventId = 3060, EventName = "api.run_orphaned", Level = LogLevel.Warning, Message = "Run {runId} of instance {instanceId} was lost and has been ended")]
    private partial void LogOrphan(RunId runId, string instanceId);

    [LoggerMessage(EventId = 3061, EventName = "api.run_maintenance_failed", Level = LogLevel.Warning, Message = "The {job} failed and is tried again: {error}")]
    private partial void LogFailed(string job, string error);
}
