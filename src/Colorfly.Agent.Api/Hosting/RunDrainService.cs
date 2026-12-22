namespace Colorfly.Agent.Api.Hosting;

/// <summary>
/// Holds back the stop of the hosted services while runs drain. Kestrel is one of them and closes its ports as soon as
/// it stops, but until then new runs must get 503 <c>SERVICE_STOPPING</c> and readiness 503 (UC-OPS-07 step 2).
/// </summary>
internal sealed class RunDrainService(ShutdownCoordinator coordinator, IHostApplicationLifetime lifetime) : IHostedLifecycleService
{
    public async Task StoppingAsync(CancellationToken cancellationToken)
    {
        // A stop without a signal (IHost.StopAsync) gets here before ApplicationStopping is raised.
        lifetime.StopApplication();
        try
        {
            await coordinator.WaitForRunsAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // HostOptions:ShutdownTimeout is over: stop now.
        }
    }

    public Task StartingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
