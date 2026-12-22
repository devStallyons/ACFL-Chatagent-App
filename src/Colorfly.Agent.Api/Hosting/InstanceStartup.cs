using System.Data.Common;
using System.Diagnostics;
using Colorfly.Agent.Core.Hosting;
using Colorfly.Agent.Migrations;

namespace Colorfly.Agent.Api.Hosting;

/// <summary>
/// The work between process start and Ready (E01 §8.1 Starting): migrates the agent DB when
/// <c>Colorfly:Db:MigrateOnStartup</c> is on (§7.4). It runs in the background, so the instance is live meanwhile.
/// After a failure the instance stays live but never becomes Ready; it must be started again.
/// </summary>
internal sealed partial class InstanceStartup : BackgroundService
{
    /// <summary>Name of the migrator connection string. Only read when the migration is on.</summary>
    public const string MigratorConnection = "AgentDbMigrator";

    private const string Actor = "agent-startup";

    private readonly TaskCompletionSource completed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly IServiceProvider services;
    private readonly IConfiguration configuration;
    private readonly IHostApplicationLifetime lifetime;
    private readonly IShutdownCoordinator shutdown;
    private readonly ILogger<InstanceStartup> logger;
    private volatile bool migrated;

    public InstanceStartup(
        IServiceProvider services,
        IConfiguration configuration,
        IHostEnvironment environment,
        IHostApplicationLifetime lifetime,
        IShutdownCoordinator shutdown,
        ILogger<InstanceStartup> logger)
    {
        this.services = services;
        this.configuration = configuration;
        this.lifetime = lifetime;
        this.shutdown = shutdown;
        this.logger = logger;
        migrated = !MigratesOnStartup(configuration, environment);
    }

    /// <summary>
    /// True once the instance may become Ready: the host has started completely (Kestrel opens its ports shortly before
    /// that) and the agent DB is migrated.
    /// </summary>
    public bool IsComplete => migrated && lifetime.ApplicationStarted.IsCancellationRequested;

    /// <summary>Completes together with <see cref="IsComplete"/>; never after a failure.</summary>
    public Task Completed => completed.Task;

    /// <summary>On in Development, off elsewhere, unless the setting says otherwise (E01 §7.4).</summary>
    public static bool MigratesOnStartup(IConfiguration configuration, IHostEnvironment environment) =>
        configuration.GetValue("Colorfly:Db:MigrateOnStartup", environment.IsDevelopment());

    /// <summary>
    /// Lets a running script finish until the drain deadline, as for runs: scripts cannot be interrupted. After that
    /// the process ends, and SQL Server rolls back the open transaction.
    /// </summary>
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, shutdown.DrainDeadline);
        await base.StopAsync(limit.Token);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!migrated)
        {
            migrated = await MigrateAsync(lifetime.ApplicationStopping);
        }

        if (migrated)
        {
            // ApplicationStarted is a token: it runs the callback at once when it has already been raised.
            lifetime.ApplicationStarted.Register(() => completed.TrySetResult());
        }
    }

    private async Task<bool> MigrateAsync(CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        try
        {
            var connectionString = configuration.GetConnectionString(MigratorConnection);
            if (string.IsNullOrWhiteSpace(connectionString))
            {
                LogFailed("(connect)", 0, $"ConnectionStrings:{MigratorConnection} is not set");
                return false;
            }

            // The database itself is created by sqlinit or the DBA.
            var report = await services.GetRequiredService<IMigrationRunner>().MigrateAsync(connectionString, createIfMissing: false, ct);
            LogScripts(report.AppliedScripts, report.Duration);
            return true;
        }
        catch (MigrationFailedException ex)
        {
            LogScripts(ex.AppliedScripts, Stopwatch.GetElapsedTime(started)); // they stay applied, and no later run reports them
            LogFailed(ex.ScriptName, ex.SqlErrorNumber, ReasonOf(ex.InnerException ?? ex));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            LogInterrupted();
        }
        catch (Exception ex)
        {
            LogFailed("(migrate)", 0, ReasonOf(ex));
        }

        return false;
    }

    // Only texts from SQL Server and the lock timeout are shown. The text of other errors can quote the connection
    // string, for example a piece of an unquoted password as an unknown keyword.
    private static string ReasonOf(Exception ex) => ex is DbException or TimeoutException ? ex.Message : ex.GetType().Name;

    private void LogScripts(IReadOnlyList<string> scripts, TimeSpan duration)
    {
        if (scripts.Count > 0)
        {
            LogMigrated(Actor, (long)duration.TotalMilliseconds, scripts);
        }
    }

    // Same event and field names as "colorfly-admin db migrate" (E01 §8.3).
    [LoggerMessage(EventId = 1004, EventName = "ops.migrated", Level = LogLevel.Information, Message = "Agent DB migrated by {actor} in {durationMs} ms: {scripts}")]
    private partial void LogMigrated(string actor, long durationMs, IReadOnlyList<string> scripts);

    [LoggerMessage(EventId = 1005, EventName = "ops.migration_failed", Level = LogLevel.Error,
        Message = "Agent DB migration failed at {step}: SQL error {sqlError}: {reason}. The instance stays not ready until it is started again")]
    private partial void LogFailed(string step, int sqlError, string reason);

    [LoggerMessage(EventId = 1006, EventName = "ops.migration_interrupted", Level = LogLevel.Information, Message = "Agent DB migration interrupted by the stop signal")]
    private partial void LogInterrupted();
}
