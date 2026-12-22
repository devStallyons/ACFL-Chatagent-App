using Colorfly.Agent.Core.Runs;

namespace Colorfly.Agent.Core.Hosting;

/// <summary>Graceful shutdown as seen by the code that executes runs (UC-OPS-07).</summary>
public interface IShutdownCoordinator
{
    /// <summary>True from the stop signal on: refuse new runs with <c>SERVICE_STOPPING</c>.</summary>
    bool IsStopping { get; }

    /// <summary>Cancelled when the drain time after the stop signal is over.</summary>
    CancellationToken DrainDeadline { get; }

    /// <summary>
    /// Registers a run in progress; <paramref name="cts"/> is cancelled at the drain deadline. Dispose it once the run
    /// has sent its last event: that marks the run as ended, and the shutdown waits for it no longer.
    /// </summary>
    void RegisterRun(RunId runId, CancellationTokenSource cts);
}
