using System.Collections.Concurrent;
using Colorfly.Agent.Core.Audit;
using Colorfly.Agent.Core.Tenancy;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Colorfly.Agent.Infrastructure.Tenancy;

/// <summary>
/// Opens pooled connections to tenant databases (E02 §3.5 steps 7-12, §3.6). Everything here exists once per tenant:
/// connection string, pool, slots and breaker. Logs and exceptions name the reason and the SQL error number, never the
/// text of a SQL error, which contains the server or the login.
/// </summary>
internal sealed partial class TenantDb : ITenantDb, ITenantChangeListener
{
    private readonly ConcurrentDictionary<Guid, TenantPool> pools = new();
    private readonly ITenantRegistry registry;
    private readonly CredentialProtector protector;
    private readonly IAuditLog audit;
    private readonly TenantDbOptions options;
    private readonly TimeProvider time;
    private readonly TenancyMetrics metrics;
    private readonly ILogger<TenantDb> logger;

    public TenantDb(
        ITenantRegistry registry,
        CredentialProtector protector,
        IAuditLog audit,
        IOptions<TenantDbOptions> options,
        TimeProvider time,
        TenancyMetrics metrics,
        ILogger<TenantDb> logger)
    {
        this.registry = registry;
        this.protector = protector;
        this.audit = audit;
        this.options = options.Value;
        this.time = time;
        this.metrics = metrics;
        this.logger = logger;
        metrics.ObservePools(() => pools.Select(p => (p.Key, p.Value.Breaker.State, p.Value.SlotsInUse)));
    }

    private TimeSpan ConnectBudget => TimeSpan.FromSeconds(options.ConnectTimeoutSeconds);

    public BreakerState GetBreakerState(Guid tenantId) =>
        pools.TryGetValue(tenantId, out var pool) ? pool.Breaker.State : BreakerState.Closed;

    public async Task<TenantConnectionLease> OpenAsync(TenantContext tenant, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(tenant);
        ct.ThrowIfCancellationRequested();

        // A tenant that was disabled meanwhile may finish its runs; a deleted one has no credentials any more.
        if (!registry.TryGetById(tenant.TenantId, out var entry) || entry.Database is not { } target)
        {
            throw Refuse(tenant.TenantId, TenantDbFailure.DbUnavailable);
        }

        var pool = pools.GetOrAdd(tenant.TenantId, _ => new(options, time));
        if (pool.SwitchTo(target))
        {
            OnBreakerClosed(tenant.TenantId, "connection_changed");
        }

        if (pool.Breaker.TryEnter() is not { } permit)
        {
            throw Refuse(tenant.TenantId, TenantDbFailure.CircuitOpen);
        }

        try
        {
            var connectionString = pool.GetConnectionString(
                target, () => protector.TryUnprotect(tenant.TenantId, target.EncryptedPassword), options);
            if (connectionString is null)
            {
                LogDecryptFailed(tenant.TenantId);
                throw Fail(tenant.TenantId, pool, permit, TenantDbFailure.CredentialDecryptFailed, 0);
            }

            return await OpenAsync(tenant.TenantId, pool, permit, connectionString, ct);
        }
        catch (Exception ex) when (ex is not TenantDbUnavailableException)
        {
            pool.Breaker.Abandoned(permit); // cancelled by the caller, or a defect: says nothing about the database
            throw;
        }
    }

    void ITenantChangeListener.OnStatusChanged(TenantStatusChanged change)
    {
        if (change.To != TenantStatus.Enabled && pools.TryGetValue(change.TenantId, out var pool))
        {
            pool.Clear();
        }
    }

    void ITenantChangeListener.OnConnectionChanged(TenantConnectionChanged change)
    {
        if (pools.TryGetValue(change.TenantId, out var pool)
            && registry.TryGetById(change.TenantId, out var entry) && entry.Database is { } target
            && pool.SwitchTo(target))
        {
            OnBreakerClosed(change.TenantId, "connection_changed");
        }
    }

    void ITenantChangeListener.OnConnectionTestPassed(Guid tenantId)
    {
        if (pools.TryGetValue(tenantId, out var pool) && pool.Breaker.Reset())
        {
            OnBreakerClosed(tenantId, "test_passed");
        }
    }

    private async Task<TenantConnectionLease> OpenAsync(Guid tenantId, TenantPool pool, int permit, string connectionString, CancellationToken ct)
    {
        var entered = time.GetTimestamp();
        var waited = !pool.Slots.Wait(0, CancellationToken.None);
        if (waited && !await pool.Slots.WaitAsync(ConnectBudget, ct))
        {
            pool.Breaker.Abandoned(permit);
            throw Refuse(tenantId, TenantDbFailure.PoolExhausted);
        }

        // From here on the slot belongs to the connection and is released after it, whatever happens.
        var connection = new SqlConnection(connectionString);
        var started = time.GetTimestamp();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var left = ConnectBudget - time.GetElapsedTime(entered);
        limit.CancelAfter(left > TimeSpan.Zero ? left : TimeSpan.Zero);

        // SqlClient does not always react to the token (name lookup, TLS handshake), so the wait for it is limited too.
        var opening = Task.Run(() => connection.OpenAsync(limit.Token), CancellationToken.None);
        try
        {
            await opening.WaitAsync(limit.Token);
        }
        catch (Exception ex)
        {
            _ = ReleaseAfterAsync(opening, connection, pool.Slots);
            ct.ThrowIfCancellationRequested();
            if (ex is OperationCanceledException && waited)
            {
                // Most of the time went into the wait for the slot: that is our load, not a failure of the database.
                pool.Breaker.Abandoned(permit);
                throw Refuse(tenantId, TenantDbFailure.PoolExhausted);
            }

            var (failure, number) = SqlFailure.OfOpen(ex);
            throw Fail(tenantId, pool, permit, failure, number);
        }

        metrics.Opened(tenantId, time.GetElapsedTime(started));
        var (session, closed) = pool.Breaker.Succeeded(permit);
        if (closed)
        {
            OnBreakerClosed(tenantId, "trial_succeeded");
        }

        return new TenantConnectionLease(
            connection,
            ex => SqlFailure.IsBrokenTransport(ex)
                ? Fail(tenantId, pool, session, TenantDbFailure.TransportBroken, (ex as SqlException)?.Number ?? 0)
                : null,
            () => pool.Slots.Release());
    }

    // An abandoned open may still succeed later. Its slot stays taken until then, so the limit per tenant holds.
    private static async Task ReleaseAfterAsync(Task opening, SqlConnection connection, SemaphoreSlim slots)
    {
        await opening.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        try
        {
            await connection.DisposeAsync();
        }
        finally
        {
            slots.Release();
        }
    }

    /// <summary>A refusal that does not count for the breaker.</summary>
    private TenantDbUnavailableException Refuse(Guid tenantId, TenantDbFailure failure)
    {
        metrics.OpenFailed(tenantId, failure);
        return new(failure);
    }

    /// <summary>A failure that counts for the breaker.</summary>
    private TenantDbUnavailableException Fail(Guid tenantId, TenantPool pool, int permit, TenantDbFailure failure, int number)
    {
        metrics.OpenFailed(tenantId, failure);
        var exception = new TenantDbUnavailableException(failure, number);
        LogUnavailable(tenantId, exception.Reason, number);
        if (pool.Breaker.Failed(permit, openAtOnce: failure == TenantDbFailure.CredentialDecryptFailed) is { } failures)
        {
            LogBreakerOpened(tenantId, exception.Reason, failures);
            _ = AuditAsync("tenant.db.breaker_opened", tenantId, exception.Reason, failures);
        }

        return exception;
    }

    private void OnBreakerClosed(Guid tenantId, string reason)
    {
        LogBreakerClosed(tenantId, reason);
        _ = AuditAsync("tenant.db.breaker_closed", tenantId, reason, 0);
    }

    // In the background: a run does not wait for this event, and it must not fail because of it.
    private async Task AuditAsync(string type, Guid tenantId, string reason, int failures)
    {
        try
        {
            await Task.Run(() => audit.WriteEventAsync(
                new(type, "system", AuditOutcome.Succeeded)
                {
                    TenantId = tenantId,
                    Payload = new Dictionary<string, object?>
                    {
                        ["actorType"] = ActorType.System,
                        ["reason"] = reason,
                        ["consecutiveFailures"] = failures,
                    },
                },
                CancellationToken.None));
        }
        catch (Exception ex)
        {
            LogAuditFailed(type, tenantId, ex.GetType().Name);
        }
    }

    [LoggerMessage(EventId = 1110, EventName = "tenant.db.unavailable", Level = LogLevel.Warning, Message = "Database of tenant {TenantId} not available: {Reason}, SQL error {SqlError}")]
    private partial void LogUnavailable(Guid tenantId, string reason, int sqlError);

    [LoggerMessage(EventId = 1111, EventName = "tenant.db.breaker_opened", Level = LogLevel.Error, Message = "Breaker of tenant {TenantId} opened after {ConsecutiveFailures} failures: {Reason}")]
    private partial void LogBreakerOpened(Guid tenantId, string reason, int consecutiveFailures);

    [LoggerMessage(EventId = 1112, EventName = "tenant.db.breaker_closed", Level = LogLevel.Information, Message = "Breaker of tenant {TenantId} closed: {Reason}")]
    private partial void LogBreakerClosed(Guid tenantId, string reason);

    [LoggerMessage(EventId = 1113, EventName = "tenant.db.keyring_unavailable", Level = LogLevel.Error,
        Message = "The SQL password of tenant {TenantId} cannot be decrypted: key or certificate missing, or a changed registry row")]
    private partial void LogDecryptFailed(Guid tenantId);

    [LoggerMessage(EventId = 1114, EventName = "tenant.db.audit_failed", Level = LogLevel.Error, Message = "Audit event {Type} of tenant {TenantId} not written: {Error}")]
    private partial void LogAuditFailed(string type, Guid tenantId, string error);

    /// <summary>What one tenant has for itself.</summary>
    private sealed class TenantPool(TenantDbOptions options, TimeProvider time)
    {
        private readonly Lock gate = new();
        private TenantDbTarget? current;
        private string? connectionString;

        public SemaphoreSlim Slots { get; } = new(options.MaxPoolSize, options.MaxPoolSize);

        public CircuitBreaker Breaker { get; } =
            new(options.Breaker.FailureThreshold, TimeSpan.FromSeconds(options.Breaker.OpenSeconds), time);

        public int SlotsInUse => options.MaxPoolSize - Slots.CurrentCount;

        /// <summary>
        /// Uses these connection data from now on. When they differ from the ones before, the old pool is cleared and the
        /// breaker closed; the result tells whether that closed an open breaker.
        /// </summary>
        public bool SwitchTo(TenantDbTarget target)
        {
            lock (gate)
            {
                if (current is null || current.SameAs(target))
                {
                    current = target;
                    return false;
                }

                ClearPool();
                current = target;
                return Breaker.Reset();
            }
        }

        /// <summary>Null when the password cannot be decrypted.</summary>
        public string? GetConnectionString(TenantDbTarget target, Func<string?> decrypt, TenantDbOptions settings)
        {
            lock (gate)
            {
                if (connectionString is not null && current?.SameAs(target) == true)
                {
                    return connectionString;
                }

                if (decrypt() is not { } password)
                {
                    return null;
                }

                var built = TenantConnectionString.ForPool(target, password, settings);
                if (current?.SameAs(target) == true)
                {
                    connectionString = built;
                }

                return built;
            }
        }

        public void Clear()
        {
            lock (gate)
            {
                ClearPool();
            }
        }

        private void ClearPool()
        {
            if (connectionString is null)
            {
                return;
            }

            using var connection = new SqlConnection(connectionString);
            SqlConnection.ClearPool(connection);
            connectionString = null;
        }
    }
}
