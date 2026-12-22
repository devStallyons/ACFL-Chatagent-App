using Colorfly.Agent.Core.Tenancy;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Colorfly.Agent.Infrastructure.Tenancy;

/// <summary>
/// Keeps <see cref="TenantRegistry"/> up to date (E02 §7.3): looks for a new generation every few seconds and reads
/// everything again at the latest every minute. After a failed read the last snapshot keeps serving. A registry that
/// is refused at the start (file permissions, damage, missing pepper) is never loaded: the instance must be restarted.
/// </summary>
internal sealed partial class RegistryCacheService(
    RegistryStore store,
    TenantRegistry registry,
    SecretHasher hasher,
    IEnumerable<ITenantChangeListener> listeners,
    IOptions<RegistryOptions> options,
    TimeProvider time,
    TenancyMetrics metrics,
    ILogger<RegistryCacheService> logger) : BackgroundService
{
    // Normally the first load takes milliseconds, and the instance has its tenants before it opens its ports.
    private static readonly TimeSpan FirstLoadWait = TimeSpan.FromSeconds(2);

    private readonly TaskCompletionSource firstAttempt = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Dictionary<Guid, DateTimeOffset?> passedTests = [];
    private long lastFullRead;

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        await base.StartAsync(cancellationToken);
        await Task.WhenAny(firstAttempt.Task, Task.Delay(FirstLoadWait, cancellationToken));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(options.Value.PollSeconds), time);
        do
        {
            try
            {
                Refresh();
            }
            catch (RegistryException ex) when (ex.Problem == RegistryProblem.Refused && registry.Generation == 0)
            {
                metrics.RefreshFailed();
                LogRefused(ex.Message);
                return;
            }
            catch (RegistryException ex)
            {
                metrics.RefreshFailed();
                LogRefreshFailed(ex.Message);
            }
            catch (Exception ex)
            {
                // An exception that leaves this method would stop the whole agent.
                metrics.RefreshFailed();
                LogRefreshFailed(ex.GetType().Name);
            }
            finally
            {
                firstAttempt.TrySetResult();
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private void Refresh()
    {
        if (hasher.Problem is { } problem)
        {
            throw new RegistryException(RegistryProblem.Refused, problem);
        }

        if (store.ReadGeneration() == registry.Generation
            && time.GetElapsedTime(lastFullRead) < TimeSpan.FromSeconds(options.Value.FullReloadSeconds))
        {
            registry.Confirm();
            return;
        }

        var (generation, rows) = store.ReadAll();
        lastFullRead = time.GetTimestamp();
        var before = registry.Entries.ToDictionary(e => e.TenantId);
        var firstLoad = registry.Generation == 0;
        var changed = generation != registry.Generation;
        registry.Replace(generation, rows.Select(r => r.ToEntry(generation)));
        if (changed)
        {
            LogLoaded(generation, rows.Count);
        }

        var testsBefore = passedTests;
        passedTests = rows.ToDictionary(
            r => r.TenantId, r => r.LastTest is { Overall: ConnectionCheckStatus.Pass or ConnectionCheckStatus.Warn } test ? test.AtUtc : null);
        if (!firstLoad)
        {
            Publish(before, testsBefore);
        }
    }

    private void Publish(Dictionary<Guid, TenantEntry> before, Dictionary<Guid, DateTimeOffset?> testsBefore)
    {
        var now = time.GetUtcNow();
        foreach (var entry in registry.Entries)
        {
            if (!before.TryGetValue(entry.TenantId, out var old))
            {
                continue; // a new tenant has no connections yet
            }

            if (old.Status != entry.Status)
            {
                Notify(l => l.OnStatusChanged(new(entry.TenantId, old.Status, entry.Status, now)));
            }

            if (old.Database is not null && entry.Database is not null && !old.Database.SameAs(entry.Database))
            {
                Notify(l => l.OnConnectionChanged(new(entry.TenantId, now)));
            }

            if (passedTests[entry.TenantId] is { } passed && testsBefore.GetValueOrDefault(entry.TenantId) != passed)
            {
                Notify(l => l.OnConnectionTestPassed(entry.TenantId));
            }
        }
    }

    private void Notify(Action<ITenantChangeListener> call)
    {
        foreach (var listener in listeners)
        {
            try
            {
                call(listener);
            }
            catch (Exception ex)
            {
                LogListenerFailed(listener.GetType().Name, ex.GetType().Name);
            }
        }
    }

    [LoggerMessage(EventId = 1101, EventName = "tenant.registry_loaded", Level = LogLevel.Information, Message = "Tenant registry loaded: generation {Generation}, {Tenants} tenants")]
    private partial void LogLoaded(long generation, int tenants);

    [LoggerMessage(EventId = 1102, EventName = "tenant.registry_refresh_failed", Level = LogLevel.Warning, Message = "Tenant registry not refreshed, the last snapshot stays in use: {Reason}")]
    private partial void LogRefreshFailed(string reason);

    [LoggerMessage(EventId = 1103, EventName = "tenant.registry_refused", Level = LogLevel.Critical,
        Message = "Tenant registry refused: {Reason} The instance stays not ready until this is corrected and it is started again")]
    private partial void LogRefused(string reason);

    [LoggerMessage(EventId = 1104, EventName = "tenant.change_listener_failed", Level = LogLevel.Error, Message = "{Listener} failed on a tenant change: {Error}")]
    private partial void LogListenerFailed(string listener, string error);
}
