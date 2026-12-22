using System.Collections.Concurrent;
using Colorfly.Agent.Core.Runs;

namespace Colorfly.Agent.Api.Chat;

/// <summary>Why a run was cancelled, as in the audit trail.</summary>
internal enum CancelReason
{
    Requested,
    Disconnected,
    Shutdown,
}

/// <summary>A run this instance works on, and the one place that decides whether it finished or was cancelled.</summary>
internal sealed partial class ActiveRun(RunId runId, Guid tenantId, ILogger logger) : IDisposable
{
    private readonly Lock gate = new();
    private CancelReason? reason;
    private bool closed;

    public RunId RunId { get; } = runId;

    /// <summary>The tenant of the run: cancel requests are read on its tenant connection (FR-SEC-009).</summary>
    public Guid TenantId { get; } = tenantId;

    /// <summary>
    /// The shutdown coordinator cancels it at the drain deadline and takes its disposal as the end of the run.
    /// </summary>
    public CancellationTokenSource Cancellation { get; } = new();

    /// <summary>Stops the run; without effect when it has been closed or cancelled before.</summary>
    public void Cancel(CancelReason why)
    {
        lock (gate)
        {
            if (closed || reason is not null || Cancellation.IsCancellationRequested)
            {
                return;
            }

            reason = why;
        }

        _ = CancelAsync();
    }

    /// <summary>From now on the result of the run is fixed. Gives the reason when it was cancelled before.</summary>
    public CancelReason? Close()
    {
        lock (gate)
        {
            closed = true;

            // Only the shutdown coordinator cancels without a reason.
            return reason ?? (Cancellation.IsCancellationRequested ? CancelReason.Shutdown : null);
        }
    }

    public void Dispose() => Cancellation.Dispose();

    // The callbacks run on the thread pool: one that blocks must not hold up the caller.
    private async Task CancelAsync()
    {
        try
        {
            await Cancellation.CancelAsync();
        }
        catch (ObjectDisposedException)
        {
            // The run has just ended.
        }
        catch (AggregateException ex)
        {
            LogCancelFailed(RunId, ex.InnerException?.GetType().Name);
        }
    }

    [LoggerMessage(EventId = 3030, EventName = "api.cancel_failed", Level = LogLevel.Error, Message = "A cancellation callback of run {runId} failed: {error}")]
    private partial void LogCancelFailed(RunId runId, string? error);
}

/// <summary>The runs this instance works on.</summary>
internal sealed class RunRegistry
{
    private readonly ConcurrentDictionary<RunId, ActiveRun> runs = new();

    public bool IsEmpty => runs.IsEmpty;

    public void Add(ActiveRun run)
    {
        if (!runs.TryAdd(run.RunId, run))
        {
            throw new InvalidOperationException("The run is already active.");
        }
    }

    public void Remove(ActiveRun run) => runs.TryRemove(new(run.RunId, run));

    public bool Contains(RunId runId) => runs.ContainsKey(runId);

    /// <summary>The tenants of the runs this instance works on now.</summary>
    public IReadOnlyList<Guid> Tenants() => [.. runs.Values.Select(run => run.TenantId).Distinct()];

    /// <summary>Stops the run if this instance works on it.</summary>
    public void Cancel(RunId runId, CancelReason why)
    {
        if (runs.TryGetValue(runId, out var run))
        {
            run.Cancel(why);
        }
    }
}
