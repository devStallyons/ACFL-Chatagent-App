using Colorfly.Agent.Core.Answers;
using Colorfly.Agent.Core.Exports;
using Colorfly.Agent.Core.Tools;
using Microsoft.Extensions.Configuration;
using Colorfly.Agent.Infrastructure.Delivery;
using Hangfire;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Colorfly.Agent.Infrastructure.Exports;

/// <summary>Registers exports and the storage of files (E09).</summary>
public static class ExportExtensions
{
    /// <summary>Needs <c>AddConversationMemory</c>, <c>AddTenantQueries</c>, <c>AddCatalogue</c> and <c>AddRowScope</c>.</summary>
    /// <param name="services">The services.</param>
    /// <param name="configuration">Settings of E09 §7.</param>
    /// <param name="startup">
    /// Completes when the instance may work: the Hangfire server of the queue <c>exports</c> waits for it. Null makes every
    /// file while the user waits and runs no server (the evaluation).
    /// </param>
    public static IServiceCollection AddExports(this IServiceCollection services, IConfiguration configuration, Func<IServiceProvider, Task>? startup = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        services.AddSingleton<ExportOptionsValidator>();
        services.AddSingleton<IValidateOptions<ExportOptions>>(sp => sp.GetRequiredService<ExportOptionsValidator>());
        services.AddSingleton<IValidateOptions<FileOptions>>(sp => sp.GetRequiredService<ExportOptionsValidator>());
        services.AddSingleton<IValidateOptions<BrowserOptions>>(sp => sp.GetRequiredService<ExportOptionsValidator>());
        services.AddOptions<ExportOptions>().Bind(configuration.GetSection(ExportOptions.Section)).ValidateOnStart();
        services.AddOptions<FileOptions>().Bind(configuration.GetSection(FileOptions.Section)).ValidateOnStart();
        services.AddOptions<BrowserOptions>().Bind(configuration.GetSection(BrowserOptions.Section)).ValidateOnStart();

        services.AddSingleton<IFileStore, LocalFileStore>();
        services.AddSingleton<SqlFileIndex>();
        services.AddSingleton<IFileDownloads>(sp => sp.GetRequiredService<SqlFileIndex>());
        services.AddSingleton<IFileRenderer, XlsxRenderer>();
        services.AddSingleton<IFileRenderer, CsvRenderer>();
        services.AddSingleton<IFileRenderer, DocxRenderer>();
        services.AddSingleton<ChromiumBrowser>(); // started at the first chart or pdf, not with the service
        services.AddSingleton<IFileRenderer, PdfRenderer>();
        services.AddSingleton<IChartRenderer, ChromiumChartRenderer>();
        services.AddSingleton<IChartPictures, ChartPictures>(); // the PNG of a chart in the chat (E08 pngUrl)
        services.AddSingleton<AnswerParts>();
        services.AddSingleton<ExportQuery>();
        services.AddSingleton<ExportJobStore>();
        services.AddSingleton(sp => new ExportBackground(startup is null ? null : sp.GetRequiredService<IExportQueue>()));
        services.AddSingleton<IExportService>(sp => ActivatorUtilities.CreateInstance<ExportService>(sp)); // needs the agent core, which a host without a model lacks
        if (startup is not null)
        {
            // UC-EXP-02: more than Exports:InlineMaxRows rows are made by the job RenderExport in the queue exports.
            var connection = configuration.GetConnectionString("AgentDb");
            services.TryAddSingleton<IExportQueue>(sp => ActivatorUtilities.CreateInstance<HangfireExportQueue>(
                sp, new Lazy<JobStorage>(() => HangfireDeliveryQueue.StorageOf(connection))));
            services.AddSingleton(sp => ActivatorUtilities.CreateInstance<ExportJobs>(sp, new Lazy<IExportQueue>(sp.GetRequiredService<IExportQueue>)));
            services.AddSingleton<IPendingExports>(sp => sp.GetRequiredService<ExportJobs>());
            services.AddSingleton<IExportCancels>(sp => sp.GetRequiredService<ExportJobs>());
            services.AddSingleton(sp => ActivatorUtilities.CreateInstance<ExportJob>(
                sp, new Lazy<ExportService>(() => (ExportService)ActivatorUtilities.CreateInstance<ExportService>(sp))));
            services.AddHostedService(sp => ActivatorUtilities.CreateInstance<ExportJobServer>(sp, startup));
        }

        services.AddSingleton<IToolBackend>(sp => new CreateExportTool(new(sp.GetRequiredService<IExportService>)));
        services.AddHostedService<FilePurge>();
        return services;
    }
}

/// <summary>
/// The Hangfire server of the queue <c>exports</c>, after the migrations of the instance. Its workers are the limit of all
/// tenants together (<c>Exports:Queue:Workers</c>, BR-EXP-E09-16). Off with <c>Exports:Queue:RunServer = false</c>.
/// </summary>
internal sealed partial class ExportJobServer(
    IServiceProvider services, Func<IServiceProvider, Task> startup, IOptions<ExportOptions> options, ILogger<ExportJobServer> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var queue = options.Value.Queue;
        if (!queue.RunServer)
        {
            return;
        }

        try
        {
            await startup(services).WaitAsync(stoppingToken);
            var storage = HangfireDeliveryQueue.StorageOf(services.GetRequiredService<IConfiguration>().GetConnectionString("AgentDb"));
            using var server = new BackgroundJobServer(
                new BackgroundJobServerOptions
                {
                    Queues = [queue.Name],
                    WorkerCount = queue.Workers,
                    Activator = new ServiceJobActivator(services),
                    ServerName = $"colorfly-exports-{Environment.MachineName}",
                    SchedulePollingInterval = TimeSpan.FromSeconds(1),
                },
                storage);
            LogStarted(queue.Workers);
            await Task.Delay(Timeout.Infinite, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // The host stops; the server waits for its jobs while it is disposed.
        }
        catch (Exception ex)
        {
            LogFailed(ex.GetType().Name); // files wait in the queue until an instance can make them
        }
    }

    [LoggerMessage(EventId = 9026, EventName = "export.server_started", Level = LogLevel.Information, Message = "The export queue runs with {workers} workers")]
    private partial void LogStarted(int workers);

    [LoggerMessage(EventId = 9027, EventName = "export.server_failed", Level = LogLevel.Error, Message = "The export queue could not start: {error}")]
    private partial void LogFailed(string error);

    private sealed class ServiceJobActivator(IServiceProvider services) : JobActivator
    {
        public override object ActivateJob(Type jobType) => services.GetRequiredService(jobType);
    }
}
