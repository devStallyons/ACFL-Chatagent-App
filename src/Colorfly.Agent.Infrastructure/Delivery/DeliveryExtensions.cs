using Colorfly.Agent.Core.Delivery;
using Colorfly.Agent.Core.Exports;
using Colorfly.Agent.Core.Jobs;
using Colorfly.Agent.Core.Schedules;
using Colorfly.Agent.Core.Tools;
using Colorfly.Agent.Infrastructure.Hosting;
using Colorfly.Agent.Infrastructure.Runs;
using Hangfire;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Colorfly.Agent.Infrastructure.Delivery;

/// <summary>Registers deliveries by email and WhatsApp (E10).</summary>
public static class DeliveryExtensions
{
    /// <summary>Needs <c>AddExports</c> and the tenant registry.</summary>
    /// <param name="services">The services.</param>
    /// <param name="configuration">Settings of E10 §7.</param>
    /// <param name="startup">
    /// Completes when the instance may work: the Hangfire server of the queue <c>deliveries</c> waits for it. Null runs no
    /// server here (the admin CLI).
    /// </param>
    public static IServiceCollection AddDelivery(this IServiceCollection services, IConfiguration configuration, Func<IServiceProvider, Task>? startup = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        services.AddDeliveryCore(configuration);
        services.AddSingleton<DeliveryService>(sp => ActivatorUtilities.CreateInstance<DeliveryService>(sp, new Lazy<Core.Exports.IExportService>(sp.GetRequiredService<IExportService>)));
        services.AddSingleton<IDeliverer>(sp => sp.GetRequiredService<DeliveryService>());
        services.AddSingleton<DeliveryJob>();
        services.TryAddSingleton<DeliveryAdmin>();
        services.AddSingleton<IContactAdmin>(sp => sp.GetRequiredService<DeliveryAdmin>());
        services.AddSingleton<WhatsAppReplies>();
        services.AddHostedService(sp => sp.GetRequiredService<WhatsAppReplies>());
        services.AddSingleton<WhatsAppWebhook>();
        services.AddSingleton<IWhatsAppWebhook>(sp => sp.GetRequiredService<WhatsAppWebhook>());
        services.TryAddSingleton<IScheduleUnsubscriber, NoSchedules>();
        services.AddSingleton<IDeliveryLinks, DeliveryLinks>();
        services.AddHostedService<DeliveryMaintenance>();
        if (startup is not null)
        {
            services.AddHostedService(sp => ActivatorUtilities.CreateInstance<DeliveryJobServer>(sp, startup));
        }

        // Off, the model is not offered the tool at all [DR-0187].
        if (configuration.GetSection(DeliveryOptions.Section).GetValue(nameof(DeliveryOptions.Enabled), true))
        {
            services.AddSingleton<IToolBackend>(sp => new ProposeDeliveryTool(new(sp.GetRequiredService<IDeliverer>)));
        }

        return services;
    }

    /// <summary>What the admin CLI needs: contacts, deliveries and templates, without the agent core.</summary>
    public static IServiceCollection AddDeliveryAdministration(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        services.AddDeliveryCore(configuration);
        services.TryAddSingleton<Schedules.ScheduleStore>();
        services.TryAddSingleton<IScheduleUnsubscriber, Schedules.ContactScheduleStops>();
        services.AddSingleton<DeliveryAdmin>();
        services.AddSingleton<IContactAdmin>(sp => sp.GetRequiredService<DeliveryAdmin>());
        return services;
    }

    private static void AddDeliveryCore(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<DeliveryOptionsValidator>();
        services.AddSingleton<IValidateOptions<DeliveryOptions>>(sp => sp.GetRequiredService<DeliveryOptionsValidator>());
        services.AddSingleton<IValidateOptions<EmailOptions>>(sp => sp.GetRequiredService<DeliveryOptionsValidator>());
        services.AddSingleton<IValidateOptions<WhatsAppOptions>>(sp => sp.GetRequiredService<DeliveryOptionsValidator>());
        services.AddOptions<DeliveryOptions>().Bind(configuration.GetSection(DeliveryOptions.Section)).ValidateOnStart();
        services.AddOptions<EmailOptions>().Bind(configuration.GetSection(EmailOptions.Section)).ValidateOnStart();
        services.AddOptions<WhatsAppOptions>().Bind(configuration.GetSection(WhatsAppOptions.Section)).ValidateOnStart();
        services.AddOptions<DeliveryKeyOptions>().Bind(configuration.GetSection(DeliveryKeyOptions.Section));

        var connection = configuration.GetConnectionString("AgentDb");
        services.AddAgentDbConnections(configuration);
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(sp => new DeliveryClock(sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton(new DeliveryData(configuration[DataFolder.Setting] ?? DataFolder.Default));
        services.AddSingleton<DeliveryStore>();
        services.AddSingleton<DeliveryKeys>();
        services.AddSingleton<SignedLinks>();
        services.AddSingleton<MimeBuilder>();
        services.AddSingleton<DeliveryEvents>();
        services.AddSingleton<WhatsAppTemplates>();
        services.TryAddSingleton<ISchedulePauses, NoSchedulePauses>();
        services.AddSingleton<IEmailSender>(sp => sp.GetRequiredService<IOptions<EmailOptions>>().Value.ProviderName == "Ses"
            ? ActivatorUtilities.CreateInstance<SesEmailSender>(sp)
            : ActivatorUtilities.CreateInstance<SmtpEmailSender>(sp));
        services.TryAddSingleton(_ => new WhatsAppTransport(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) }));
        services.AddSingleton<IWhatsAppClient>(sp => sp.GetRequiredService<IOptions<WhatsAppOptions>>().Value.IsLive
            ? ActivatorUtilities.CreateInstance<GraphWhatsAppClient>(sp)
            : ActivatorUtilities.CreateInstance<StubWhatsAppClient>(sp));
        services.TryAddSingleton<IDeliveryQueue>(_ => new HangfireDeliveryQueue(new(() => HangfireDeliveryQueue.StorageOf(connection))));
    }
}

/// <summary>
/// The Hangfire server of the queue <c>deliveries</c>, after the migrations of the instance (they install the schema
/// <c>hangfire</c>). Off with <c>Colorfly:Delivery:Queue:RunServer = false</c>.
/// </summary>
internal sealed partial class DeliveryJobServer(
    IServiceProvider services, Func<IServiceProvider, Task> startup, IOptions<DeliveryOptions> options, ILogger<DeliveryJobServer> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Queue.RunServer)
        {
            return;
        }

        try
        {
            await startup(services).WaitAsync(stoppingToken);
            var storage = HangfireDeliveryQueue.StorageOf(services.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>().GetConnectionString("AgentDb"));
            using var server = new BackgroundJobServer(
                new BackgroundJobServerOptions
                {
                    Queues = [HangfireDeliveryQueue.Queue],
                    WorkerCount = options.Value.Queue.Workers,
                    Activator = new ServiceJobActivator(services),
                    ServerName = $"colorfly-{Environment.MachineName}",
                    SchedulePollingInterval = TimeSpan.FromSeconds(5),
                },
                storage);
            LogStarted(options.Value.Queue.Workers);
            await Task.Delay(Timeout.Infinite, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // The host stops; the server waits for its jobs while it is disposed.
        }
        catch (Exception ex)
        {
            LogFailed(ex.GetType().Name); // deliveries wait in the queue until an instance can send them
        }
    }

    [LoggerMessage(EventId = 10401, EventName = "deliveries.server_started", Level = LogLevel.Information, Message = "The delivery queue runs with {workers} workers")]
    private partial void LogStarted(int workers);

    [LoggerMessage(EventId = 10402, EventName = "deliveries.server_failed", Level = LogLevel.Error, Message = "The delivery queue could not start: {error}")]
    private partial void LogFailed(string error);

    private sealed class ServiceJobActivator(IServiceProvider services) : JobActivator
    {
        public override object ActivateJob(Type jobType) => services.GetRequiredService(jobType);
    }
}

/// <summary>
/// The periodic jobs of E10: <c>confirmations-expire</c> and the recovery of lost delivery jobs every 5 minutes, upkeep of
/// receipts and windows every hour, and <c>whatsapp-template-sync</c> once a day and at the start when no template is known.
/// </summary>
internal sealed partial class DeliveryMaintenance(
    DeliveryStore store, DeliveryJob job, WhatsAppTemplates templates, DeliveryClock clock, ILogger<DeliveryMaintenance> logger) : BackgroundService
{
    private static readonly TimeSpan FirstWait = TimeSpan.FromMinutes(1); // the migrations run while the service starts
    private static readonly TimeSpan Every = TimeSpan.FromMinutes(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(FirstWait, stoppingToken);
            for (var round = 0; ; round++)
            {
                try
                {
                    await RunOnceAsync(cleanUp: round % 12 == 0, sync: round % 288 == 0, stoppingToken);
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    LogFailed(ex.GetType().Name);
                }

                await Task.Delay(Every, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // The host stops.
        }
    }

    /// <summary>One round. Internal for the tests.</summary>
    internal async Task RunOnceAsync(bool cleanUp, bool sync, CancellationToken ct)
    {
        await store.ExpireConfirmationsAsync(SystemJob.DeliveryMaintenance, clock.GetUtcNow(), ct);
        await job.RecoverAsync(ct);
        if (cleanUp)
        {
            await store.CleanUpAsync(clock.GetUtcNow(), ct);
        }

        if (sync || (await store.ListTemplatesAsync(ct)).Count == 0)
        {
            await templates.SyncAsync(ct);
        }
    }

    [LoggerMessage(EventId = 10403, EventName = "deliveries.maintenance_failed", Level = LogLevel.Warning, Message = "Upkeep of deliveries failed: {error}")]
    private partial void LogFailed(string error);
}
