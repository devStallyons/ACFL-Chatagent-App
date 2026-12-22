using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using Colorfly.Agent.Core.Audit;
using Colorfly.Agent.Core.Conversations;
using Colorfly.Agent.Core.Runs;

namespace Colorfly.Agent.Api.Chat;

/// <summary>
/// Audit events about refused requests (E03 §8.3). They are written in the background, so that the time of an answer
/// tells nothing about the reason. The queue is limited: when the agent database cannot keep up, events are dropped and
/// counted in the log.
/// </summary>
internal sealed partial class SecurityEvents(IAuditLog audit, ChatTelemetry telemetry, TimeProvider time, ILogger<SecurityEvents> logger) : BackgroundService, IForeignReferenceLog
{
    private const int MaxQueued = 1_000;
    private const int MaxSampleKeys = 10_000;

    private static readonly TimeSpan SampleInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan DrainTime = TimeSpan.FromSeconds(2);

    private readonly Channel<AuditEvent> queue = Channel.CreateBounded<AuditEvent>(new BoundedChannelOptions(MaxQueued) { SingleReader = true });
    private readonly Lock gate = new();
    private readonly Dictionary<string, long> lastSample = new(StringComparer.Ordinal);
    private long dropped;

    /// <param name="address">Client IP.</param>
    /// <param name="identifier">Tenant identifier as sent.</param>
    /// <param name="client"><c>X-Colorfly-Client</c> as sent.</param>
    /// <param name="reason">Why the login failed; never told to the client.</param>
    /// <param name="tenantId">The tenant, when the identifier exists.</param>
    public void AuthFailed(IPAddress address, string identifier, string? client, string reason, Guid? tenantId) => Enqueue(
        new AuditEvent("auth_failed", "system", AuditOutcome.Failed)
        {
            TenantId = tenantId,
            Payload = new Dictionary<string, object?>
            {
                ["ip"] = address.ToString(),
                ["identifier"] = Shorten(identifier),
                ["reason"] = reason,
                ["client"] = client is not null && UserHeaders.IsClient(client) ? client : null,
            },
        });

    /// <summary>A disabled tenant: the secret is right, so its app goes on calling. One event per minute and IP.</summary>
    public void TenantDisabled(IPAddress address, string identifier, string? client, Guid tenantId)
    {
        if (IsDue($"disabled/{tenantId}/{address}"))
        {
            AuthFailed(address, identifier, client, "disabled", tenantId);
        }
    }

    public void IpBlocked(IPAddress address, LoginBlock block) => Enqueue(
        new AuditEvent("ip_blocked", "system", AuditOutcome.Succeeded)
        {
            Payload = new Dictionary<string, object?> { ["ip"] = address.ToString(), ["failures"] = block.Failures, ["until"] = block.Until },
        });

    /// <summary>A request of a blocked user. One event per minute and user.</summary>
    public void UserBlocked(TenantUserContext caller)
    {
        if (IsDue($"blocked/{caller.TenantId}/{caller.UserId}"))
        {
            Enqueue(new AuditEvent("user_refused", caller.UserId, AuditOutcome.Failed)
            {
                TenantId = caller.TenantId,
                Payload = new Dictionary<string, object?> { ["userCode"] = caller.UserId },
            });
        }
    }

    /// <summary>One event per minute, user and limit.</summary>
    public void RateLimited(TenantUserContext caller, string limit)
    {
        if (IsDue($"limit/{caller.TenantId}/{caller.UserId}/{limit}"))
        {
            Enqueue(new AuditEvent("rate_limited", caller.UserId, AuditOutcome.Failed)
            {
                TenantId = caller.TenantId,
                Payload = new Dictionary<string, object?> { ["userCode"] = caller.UserId, ["limit"] = limit },
            });
        }
    }

    /// <summary>The caller used an id of another user or tenant. Only the hash of the id is stored.</summary>
    public void ForeignReference(TenantUserContext caller, string refType, string id)
    {
        telemetry.CountForeignReference(refType, caller.TenantId);
        Enqueue(new AuditEvent("foreign_ref_attempt", caller.UserId, AuditOutcome.Failed)
        {
            TenantId = caller.TenantId,
            Payload = new Dictionary<string, object?>
            {
                ["userCode"] = caller.UserId,
                ["refType"] = refType,
                ["refIdHash"] = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(id))),
            },
        });
    }

    /// <summary>The request named a tenant or a database, which has no effect (E15 §3.1).</summary>
    /// <param name="caller">The caller.</param>
    /// <param name="runId">The run.</param>
    /// <param name="hints">From <see cref="TenantHints"/>.</param>
    public void TenantHintsIgnored(TenantUserContext caller, RunId runId, IReadOnlyList<string> hints) => Enqueue(
        new AuditEvent("security.tenant_hints_ignored", caller.UserId, AuditOutcome.NoOp)
        {
            TenantId = caller.TenantId,
            RunId = runId.Value,
            Payload = new Dictionary<string, object?> { ["userCode"] = caller.UserId, ["ignoredTenantHints"] = hints },
        });

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        queue.Writer.TryComplete();
        try
        {
            await (ExecuteTask ?? Task.CompletedTask).WaitAsync(DrainTime, time, cancellationToken);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            LogNotWritten(queue.Reader.Count);
        }

        await base.StopAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var auditEvent in queue.Reader.ReadAllAsync(stoppingToken))
        {
            if (Interlocked.Exchange(ref dropped, 0) is > 0 and var count)
            {
                LogDropped(count);
            }

            try
            {
                await audit.WriteEventAsync(auditEvent, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                LogFailed(auditEvent.Type, ex.GetType().Name);
            }
        }
    }

    // The app may have mixed up the two values: a secret must not get into the audit trail.
    private static string Shorten(string identifier) =>
        identifier.Contains("sk_", StringComparison.OrdinalIgnoreCase) ? "(masked)" : identifier[..Math.Min(identifier.Length, 32)];

    private void Enqueue(AuditEvent auditEvent)
    {
        if (!queue.Writer.TryWrite(auditEvent))
        {
            Interlocked.Increment(ref dropped);
        }
    }

    private bool IsDue(string key)
    {
        lock (gate)
        {
            if (lastSample.TryGetValue(key, out var last) && time.GetElapsedTime(last) < SampleInterval)
            {
                return false;
            }

            if (lastSample.Count >= MaxSampleKeys)
            {
                foreach (var old in lastSample.Where(s => time.GetElapsedTime(s.Value) >= SampleInterval).Select(s => s.Key).ToList())
                {
                    lastSample.Remove(old);
                }

                if (lastSample.Count >= MaxSampleKeys)
                {
                    Interlocked.Increment(ref dropped);
                    return false;
                }
            }

            lastSample[key] = time.GetTimestamp();
            return true;
        }
    }

    [LoggerMessage(EventId = 3001, EventName = "api.audit_failed", Level = LogLevel.Error, Message = "Audit event {type} was not stored: {error}")]
    private partial void LogFailed(string type, string error);

    [LoggerMessage(EventId = 3002, EventName = "api.audit_dropped", Level = LogLevel.Error, Message = "{count} security audit events were dropped: the queue was full")]
    private partial void LogDropped(long count);

    [LoggerMessage(EventId = 3003, EventName = "api.audit_not_drained", Level = LogLevel.Error, Message = "{count} security audit events were not stored before the stop")]
    private partial void LogNotWritten(int count);
}
