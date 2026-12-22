using Colorfly.Agent.Core.Catalogues;
using Colorfly.Agent.Infrastructure.Catalogues;
using Colorfly.Agent.Infrastructure.Delivery;
using Hangfire;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Colorfly.Agent.Infrastructure.Admin;

/// <summary>The background jobs of the admin API (E14 §3.13): Hangfire queue <c>admin</c>.</summary>
public static class AdminJobExtensions
{
    /// <summary>Off with <c>Admin:Jobs:RunServer = false</c>: then the jobs wait in the queue for another instance.</summary>
    public const string RunServerSetting = "Admin:Jobs:RunServer";

    /// <summary>Needs <c>AddCatalogue</c> and <c>AddAdministration</c>.</summary>
    /// <param name="services">The services.</param>
    /// <param name="configuration">Settings, <c>ConnectionStrings:AgentDb</c>.</param>
    /// <param name="startup">Completes when the instance may work; the server of the queue waits for it.</param>
    public static IServiceCollection AddAdminJobs(this IServiceCollection services, IConfiguration configuration, Func<IServiceProvider, Task> startup)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var connection = configuration.GetConnectionString("AgentDb");
        services.AddSingleton<HarvestJob>();
        services.TryAddSingleton<IHarvestJobs>(_ => new HangfireHarvestJobs(new(() => HangfireDeliveryQueue.StorageOf(connection))));
        services.AddHostedService(sp => ActivatorUtilities.CreateInstance<AdminJobServer>(sp, startup));
        return services;
    }
}

/// <summary>The Hangfire server of the queue <c>admin</c>, with one worker, after the migrations of the instance.</summary>
internal sealed partial class AdminJobServer(
    IServiceProvider services, Func<IServiceProvider, Task> startup, IConfiguration configuration, ILogger<AdminJobServer> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!configuration.GetValue(AdminJobExtensions.RunServerSetting, true))
        {
            return;
        }

        try
        {
            await startup(services).WaitAsync(stoppingToken);
            using var server = new BackgroundJobServer(
                new BackgroundJobServerOptions
                {
                    Queues = [HarvestJob.Queue],
                    WorkerCount = 1,
                    Activator = new ServiceJobActivator(services),
                    ServerName = $"colorfly-admin-{Environment.MachineName}",
                    SchedulePollingInterval = TimeSpan.FromSeconds(15),
                },
                HangfireDeliveryQueue.StorageOf(configuration.GetConnectionString("AgentDb")));
            LogStarted();
            await Task.Delay(Timeout.Infinite, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // The host stops; the server waits for its job while it is disposed.
        }
        catch (Exception ex)
        {
            LogFailed(ex.GetType().Name); // the jobs wait in the queue until an instance can run them
        }
    }

    [LoggerMessage(EventId = 14101, EventName = "admin_jobs.server_started", Level = LogLevel.Information, Message = "The admin job queue runs")]
    private partial void LogStarted();

    [LoggerMessage(EventId = 14102, EventName = "admin_jobs.server_failed", Level = LogLevel.Error, Message = "The admin job queue cannot run: {error}")]
    private partial void LogFailed(string error);

    private sealed class ServiceJobActivator(IServiceProvider services) : JobActivator
    {
        public override object ActivateJob(Type jobType) => services.GetRequiredService(jobType);
    }
}
