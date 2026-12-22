using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace Colorfly.Agent.Api.Telemetry;

/// <summary>
/// Sends the remaining telemetry after every other service has stopped, within 2 s and within the shutdown timeout.
/// Without it the three providers do so one after the other when they are disposed, with 5 s each, and a collector that
/// hangs would push the end of the process past the 30 s of UC-OPS-07.
/// </summary>
internal sealed class TelemetryFlushService(TracerProvider traces, MeterProvider metrics, LoggerProvider logs) : IHostedLifecycleService
{
    private const int FlushMilliseconds = 2000;

    public async Task StoppedAsync(CancellationToken cancellationToken)
    {
        // Shutdown blocks, and works only once: disposing the providers later does not wait again.
        var flush = Task.WhenAll(
            Task.Run(() => traces.Shutdown(FlushMilliseconds), CancellationToken.None),
            Task.Run(() => metrics.Shutdown(FlushMilliseconds), CancellationToken.None),
            Task.Run(() => logs.Shutdown(FlushMilliseconds), CancellationToken.None));
        try
        {
            await flush.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // HostOptions:ShutdownTimeout is over: drop what is left.
        }
    }

    public Task StartingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
