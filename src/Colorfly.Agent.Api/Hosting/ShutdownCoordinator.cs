using System.Collections.Concurrent;
using Colorfly.Agent.Core.Hosting;
using Colorfly.Agent.Core.Runs;
using Microsoft.Extensions.Options;

namespace Colorfly.Agent.Api.Hosting;

/// <summary>Drains and then cancels the runs in progress after the stop signal (UC-OPS-07).</summary>
public sealed partial class ShutdownCoordinator : IShutdownCoordinator, IDisposable
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(100);

    private readonly ConcurrentDictionary<RunId, CancellationTokenSource> runs = new();
    private readonly CancellationTokenSource deadline = new();
    private readonly IHostApplicationLifetime lifetime;
    private readonly TimeProvider time;
    private readonly ILogger<ShutdownCoordinator> logger;
    private readonly ITimer timer;
    private readonly CancellationTokenRegistration stopping;

    public ShutdownCoordinator(
        IHostApplicationLifetime lifetime, IOptions<ShutdownOptions> options, TimeProvider time, ILogger<ShutdownCoordinator> logger)
    {
        ArgumentNullException.ThrowIfNull(lifetime);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(time);
        this.lifetime = lifetime;
        this.time = time;
        this.logger = logger;
        DrainDeadline = deadline.Token;
        var drain = TimeSpan.FromSeconds(options.Value.RunDrainSeconds);
        timer = time.CreateTimer(_ => CancelRuns(), state: null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        stopping = lifetime.ApplicationStopping.Register(() =>
        {
            timer.Change(drain, Timeout.InfiniteTimeSpan);
            LogStopping(InFlightRuns);
        });
    }

    public bool IsStopping => lifetime.ApplicationStopping.IsCancellationRequested;

    public CancellationToken DrainDeadline { get; }

    /// <summary>Registered runs that have not ended yet.</summary>
    public int InFlightRuns
    {
        get
        {
            RemoveEndedRuns();
            return runs.Count;
        }
    }

    public void RegisterRun(RunId runId, CancellationTokenSource cts)
    {
        ArgumentNullException.ThrowIfNull(cts);
        RemoveEndedRuns(); // else the list would grow with every run of a long-lived instance
        if (!runs.TryAdd(runId, cts))
        {
            throw new ArgumentException($"Run {runId.Value} is already registered.", nameof(runId));
        }

        // Registered after CancelRuns went through the list.
        if (DrainDeadline.IsCancellationRequested)
        {
            _ = CancelAsync(cts);
        }
    }

    /// <summary>Completes when no run is in progress or the drain deadline has passed.</summary>
    public async Task WaitForRunsAsync(CancellationToken ct)
    {
        while (!DrainDeadline.IsCancellationRequested && InFlightRuns > 0)
        {
            await Task.Delay(PollInterval, time, ct);
        }
    }

    public void Dispose()
    {
        stopping.Dispose();
        timer.Dispose();
        deadline.Dispose();
    }

    private void RemoveEndedRuns()
    {
        foreach (var run in runs.Where(r => HasEnded(r.Value)))
        {
            runs.TryRemove(run);
        }
    }

    // Every run is cancelled without waiting for the callbacks of the one before: a callback can block.
    private void CancelRuns()
    {
        _ = CancelAsync(deadline);
        foreach (var run in runs.Values)
        {
            _ = CancelAsync(run);
        }
    }

    // Marks the source as cancelled before it returns; the callbacks run on the thread pool. Never fails, as nobody
    // awaits it.
    private async Task CancelAsync(CancellationTokenSource cts)
    {
        try
        {
            await cts.CancelAsync();
        }
        catch (ObjectDisposedException)
        {
            // The run has just ended.
        }
        catch (AggregateException ex)
        {
            LogCancelFailed(ex);
        }
    }

    private static bool HasEnded(CancellationTokenSource cts)
    {
        try
        {
            _ = cts.Token;
            return false;
        }
        catch (ObjectDisposedException)
        {
            return true;
        }
    }

    [LoggerMessage(EventId = 1002, EventName = "ops.stopping", Level = LogLevel.Information, Message = "Stopping with {InFlightRuns} runs in flight")]
    private partial void LogStopping(int inFlightRuns);

    [LoggerMessage(EventId = 1003, EventName = "ops.cancel_failed", Level = LogLevel.Error, Message = "A cancellation callback failed at the drain deadline")]
    private partial void LogCancelFailed(Exception exception);
}
