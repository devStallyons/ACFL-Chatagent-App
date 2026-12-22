using System.Diagnostics.Metrics;
using Colorfly.Agent.Api.Hosting;
using Colorfly.Agent.Api.Telemetry;
using Colorfly.Agent.Core.Hosting;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Colorfly.Agent.Api.Health;

/// <summary>
/// Evaluates readiness in the background, once the startup is complete and then every 10 s: feeds the gauge
/// <c>colorfly.instance.ready</c> and logs <c>ops.started</c> the first time the instance is Ready (E01 §8.1, §8.3).
/// </summary>
internal sealed partial class InstanceReadiness : BackgroundService
{
    private static readonly TimeSpan Period = TimeSpan.FromSeconds(10);

    private readonly HealthCheckService health;
    private readonly InstanceStartup startup;
    private readonly IBuildInfo build;
    private readonly IDataFileVersions data;
    private readonly InstanceId instance;
    private readonly ILogger<InstanceReadiness> logger;
    private volatile bool ready;

    public InstanceReadiness(
        HealthCheckService health,
        InstanceStartup startup,
        IMeterFactory meters,
        IShutdownCoordinator coordinator,
        IBuildInfo build,
        IDataFileVersions data,
        InstanceId instance,
        ILogger<InstanceReadiness> logger)
    {
        this.health = health;
        this.startup = startup;
        this.build = build;
        this.data = data;
        this.instance = instance;
        this.logger = logger;
        meters.Create(TelemetrySetup.MeterName).CreateObservableGauge(
            "colorfly.instance.ready",
            () => ready && !coordinator.IsStopping ? 1 : 0,
            unit: "1",
            description: "1 while every readiness check passes, else 0");
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await startup.Completed.WaitAsync(stoppingToken);

        var started = false;
        using var timer = new PeriodicTimer(Period);
        do
        {
            var report = await health.CheckHealthAsync(HealthEndpoints.IsReadyCheck, stoppingToken);
            ready = report.Status == HealthStatus.Healthy;
            if (ready && !started)
            {
                started = true;
                LogStarted(build.Version, build.BuildSha, data.CatalogueVersion, data.PromptVersion, data.ToolsVersion, instance.Value);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    [LoggerMessage(EventId = 1001, EventName = "ops.started", Level = LogLevel.Information,
        Message = "Instance {InstanceId} ready: version {Version}, build {BuildSha}, catalogue {CatalogueVersion}, prompts {PromptVersion}, tools {ToolsVersion}")]
    private partial void LogStarted(
        string version, string buildSha, string catalogueVersion, string promptVersion, string toolsVersion, string instanceId);
}
