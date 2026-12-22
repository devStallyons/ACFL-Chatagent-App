namespace Colorfly.Agent.Core.Tenancy;

/// <summary>A tenant got another status, in this process or another one.</summary>
public sealed record TenantStatusChanged(Guid TenantId, TenantStatus From, TenantStatus To, DateTimeOffset AtUtc);

/// <summary>Host, database, login, password or TLS mode of a tenant changed.</summary>
public sealed record TenantConnectionChanged(Guid TenantId, DateTimeOffset AtUtc);

/// <summary>
/// In-process notifications after the snapshot was replaced (E02 §7.3). Register an implementation as a singleton to
/// receive them; E11 uses the status change to pause schedules. They are called one after the other and must not block.
/// Changes made while the process was not running are not reported.
/// </summary>
public interface ITenantChangeListener
{
    void OnStatusChanged(TenantStatusChanged change)
    {
    }

    void OnConnectionChanged(TenantConnectionChanged change)
    {
    }

    /// <summary>A connection test of the tenant succeeded, which closes its breaker (BR-TEN-E02-17).</summary>
    void OnConnectionTestPassed(Guid tenantId)
    {
    }
}
