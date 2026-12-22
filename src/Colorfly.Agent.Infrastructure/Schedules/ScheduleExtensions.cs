using System.Text.Json;
using System.Text.Json.Nodes;
using Colorfly.Agent.Core.Delivery;
using Colorfly.Agent.Core.Exports;
using Colorfly.Agent.Core.Runs.Events;
using Colorfly.Agent.Core.Schedules;
using Colorfly.Agent.Core.Tenancy;
using Colorfly.Agent.Core.Tools;
using Colorfly.Agent.Infrastructure.Delivery;
using Hangfire;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Colorfly.Agent.Infrastructure.Schedules;

/// <summary>Registers schedules of reports (E11).</summary>
public static class ScheduleExtensions
{
    /// <summary>Needs <c>AddDelivery</c>, <c>AddExports</c> and the query services.</summary>
    /// <param name="services">The services.</param>
    /// <param name="configuration">Settings of E11 §7.</param>
    /// <param name="startup">
    /// Completes when the instance may work: the dispatcher and the Hangfire server of the queue <c>schedules</c> wait
    /// for it. Null runs neither here.
    /// </param>
    public static IServiceCollection AddSchedules(this IServiceCollection services, IConfiguration configuration, Func<IServiceProvider, Task>? startup = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        services.AddSingleton<IValidateOptions<ScheduleOptions>, ScheduleOptionsValidator>();
        var section = configuration.GetSection(ScheduleOptions.Section);
        services.AddOptions<ScheduleOptions>()
            .Bind(section)
            .PostConfigure(options => options.MisfireWindow = ScheduleOptions.HoursOf(section[nameof(ScheduleOptions.MisfireWindow)]) ?? options.MisfireWindow)
            .ValidateOnStart();
        services.AddSingleton(sp => new ScheduleClock(sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<ScheduleStore>();
        services.AddSingleton<SchedulePauseSync>();
        services.RemoveAll<ISchedulePauses>();
        services.AddSingleton<ISchedulePauses>(sp => sp.GetRequiredService<SchedulePauseSync>());
        services.AddSingleton<ITenantChangeListener>(sp => sp.GetRequiredService<SchedulePauseSync>());
        services.AddSingleton<ScheduleService>();
        services.AddSingleton<IScheduler>(sp => sp.GetRequiredService<ScheduleService>());
        services.RemoveAll<IScheduleUnsubscriber>();
        services.AddSingleton<IScheduleUnsubscriber>(sp => sp.GetRequiredService<ScheduleService>());
        services.AddSingleton<ScheduleRunJob>();
        services.AddSingleton<ScheduleDispatcher>();
        var connection = configuration.GetConnectionString("AgentDb");
        services.TryAddSingleton<IScheduleQueue>(_ => new HangfireScheduleQueue(new(() => HangfireDeliveryQueue.StorageOf(connection))));
        if (startup is not null)
        {
            services.AddHostedService(sp => ActivatorUtilities.CreateInstance<ScheduleServer>(sp, startup));
        }

        // Off, the model is not offered the tools at all.
        if (configuration.GetSection(ScheduleOptions.Section).GetValue(nameof(ScheduleOptions.Enabled), true))
        {
            services.AddSingleton<IToolBackend>(sp => new ProposeScheduleTool(sp.GetRequiredService<IScheduler>()));
            services.AddSingleton<IToolBackend>(sp => new ListSchedulesTool(sp.GetRequiredService<IScheduler>()));
            services.AddSingleton<IToolBackend>(sp => new ProposeStopScheduleTool(sp.GetRequiredService<IScheduler>()));
        }

        return services;
    }
}

/// <summary>
/// The pause sync and the dispatcher tick every minute, and the Hangfire server of the queue <c>schedules</c>, after the
/// migrations of the instance. The server is off with <c>Colorfly:Schedules:Queue:RunServer = false</c>; the tick of
/// every instance is safe, because due rows are locked and skipped by the others (FR-SCH-009), and so is the pause
/// sync, which changes a schedule only when it is still as read. The sync comes first, so that a schedule of a tenant
/// disabled in the last minute is paused rather than skipped.
/// </summary>
internal sealed class ScheduleServer(
    IServiceProvider services,
    Func<IServiceProvider, Task> startup,
    SchedulePauseSync pauses,
    ScheduleDispatcher dispatcher,
    IOptions<ScheduleOptions> options,
    ILogger<ScheduleServer> logger)
    : BackgroundService
{
    private static readonly TimeSpan Every = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await startup(services).WaitAsync(stoppingToken);
            using var server = options.Value.Queue.RunServer ? Start() : null;
            if (!options.Value.Queue.RunDispatcher)
            {
                await Task.Delay(Timeout.Infinite, stoppingToken);
            }

            while (options.Value.Queue.RunDispatcher && !stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await pauses.SyncAsync(stoppingToken);
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    ScheduleLog.PauseSyncFailed(logger, ex.GetType().Name);
                }

                try
                {
                    await dispatcher.TickAsync(stoppingToken);
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    ScheduleLog.TickFailed(logger, ex.GetType().Name);
                }

                await Task.Delay(Every, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // The host stops; the server waits for its jobs while it is disposed.
        }
        catch (Exception ex)
        {
            ScheduleLog.ServerFailed(logger, ex.GetType().Name);
        }
    }

    private BackgroundJobServer Start()
    {
        var storage = HangfireDeliveryQueue.StorageOf(services.GetRequiredService<IConfiguration>().GetConnectionString("AgentDb"));
        var server = new BackgroundJobServer(
            new BackgroundJobServerOptions
            {
                Queues = [HangfireScheduleQueue.Queue],
                WorkerCount = options.Value.Queue.Workers,
                Activator = new ServiceJobActivator(services),
                ServerName = $"colorfly-schedules-{Environment.MachineName}",
                SchedulePollingInterval = TimeSpan.FromSeconds(15),
            },
            storage);
        ScheduleLog.Started(logger, options.Value.Queue.Workers);
        return server;
    }

    private sealed class ServiceJobActivator(IServiceProvider services) : JobActivator
    {
        public override object ActivateJob(Type jobType) => services.GetRequiredService(jobType);
    }
}

/// <summary>The tool <c>propose_schedule</c>: checks and gives a card; never schedules (FR-SCH-001).</summary>
internal sealed class ProposeScheduleTool(IScheduler scheduler) : IToolBackend
{
    public string Name => "propose_schedule";

    public async Task<ToolResult> ExecuteAsync(ToolCall toolCall, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(toolCall);
        var arguments = toolCall.Arguments;
        var recurrence = arguments.GetProperty("recurrence");
        var parameters = new Dictionary<string, string>(StringComparer.Ordinal);
        if (arguments.TryGetProperty("parameters", out var list))
        {
            foreach (var parameter in list.EnumerateArray())
            {
                parameters[parameter.GetProperty("name").GetString()!] = parameter.GetProperty("value").GetString()!;
            }
        }

        var proposal = new ScheduleProposal(
            arguments.GetProperty("specSource").GetString()!,
            arguments.TryGetProperty("reportId", out var report) ? report.GetString() : null,
            parameters,
            new RecurrenceArgs(
                recurrence.GetProperty("freq").GetString()!,
                recurrence.TryGetProperty("byDay", out var days) ? [.. days.EnumerateArray().Select(day => day.GetString()!)] : [],
                recurrence.TryGetProperty("byMonthDay", out var monthDays) ? [.. monthDays.EnumerateArray().Select(day => day.GetInt32())] : [],
                recurrence.TryGetProperty("hour", out var hour) ? hour.GetInt32() : null,
                recurrence.TryGetProperty("minute", out var minute) ? minute.GetInt32() : null,
                recurrence.TryGetProperty("timeWord", out var word) ? word.GetString() : null)
            {
                Interval = recurrence.TryGetProperty("interval", out var interval) ? interval.GetInt32() : 1,
            },
            arguments.TryGetProperty("format", out var format) ? format.Deserialize<FileFormat>() : null,
            arguments.GetProperty("channel").GetString()!);
        try
        {
            var card = await scheduler.ProposeAsync(toolCall, proposal, ct);
            return ToolResult.Success(new JsonObject
            {
                ["confirmationId"] = card.ConfirmationId,
                ["summary"] = card.Summary,
                ["status"] = "awaiting_confirmation",
            }) with { Confirmation = card };
        }
        catch (ScheduleException ex)
        {
            return ToolResult.Failure(new(ex.Code, ex.Message, ex.Path, [], ex.Retryable));
        }
    }
}

/// <summary>The tool <c>list_schedules</c> (UC-SCH-02a).</summary>
internal sealed class ListSchedulesTool(IScheduler scheduler) : IToolBackend
{
    public string Name => "list_schedules";

    public async Task<ToolResult> ExecuteAsync(ToolCall toolCall, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(toolCall);
        var includeStopped = toolCall.Arguments.TryGetProperty("includeStopped", out var value) && value.ValueKind == JsonValueKind.True;
        var schedules = await scheduler.ListAsync(toolCall.Run.Caller, includeStopped, ct);
        return ToolResult.Success(new JsonObject
        {
            ["schedules"] = new JsonArray([.. schedules.Select(schedule => (JsonNode)new JsonObject
            {
                ["id"] = schedule.Id,
                ["title"] = schedule.Title,
                ["recurrence"] = schedule.RecurrenceText,
                ["nextRunAt"] = schedule.NextRunAt is { } next ? ScheduleService.IndiaText(next) : null,
                ["format"] = schedule.Format,
                ["channel"] = schedule.Channel,
                ["status"] = schedule.Status,
                ["lastRun"] = schedule.LastRun?.Outcome,
            })]),
        });
    }
}

/// <summary>The tool <c>propose_stop_schedule</c> (UC-SCH-02b): a card; nothing stops before the approval.</summary>
internal sealed class ProposeStopScheduleTool(IScheduler scheduler) : IToolBackend
{
    public string Name => "propose_stop_schedule";

    public async Task<ToolResult> ExecuteAsync(ToolCall toolCall, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(toolCall);
        var ids = toolCall.Arguments.GetProperty("scheduleIds").EnumerateArray().Select(id => Guid.Parse(id.GetString()!)).ToList();
        try
        {
            var card = await scheduler.ProposeStopAsync(toolCall, ids, ct);
            return ToolResult.Success(new JsonObject
            {
                ["confirmationId"] = card.ConfirmationId,
                ["summary"] = card.Summary,
                ["status"] = "awaiting_confirmation",
            }) with { Confirmation = card };
        }
        catch (ScheduleException ex)
        {
            return ToolResult.Failure(new(ex.Code, ex.Message, ex.Path, [], ex.Retryable));
        }
    }
}
