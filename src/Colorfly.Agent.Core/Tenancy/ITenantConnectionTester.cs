namespace Colorfly.Agent.Core.Tenancy;

/// <summary>Proves that a tenant database is reachable, complete and read-only for the agent (E02 §5.5).</summary>
public interface ITenantConnectionTester
{
    /// <summary>Runs the checks on a registered tenant. Stores and audits nothing: that is <see cref="ITenantAdmin.TestAsync"/>.</summary>
    /// <exception cref="TenantAdminException">The tenant is unknown or deleted, or the registry cannot be read.</exception>
    Task<ConnectionTestReport> TestAsync(Guid tenantId, TimeSpan budget, CancellationToken ct);
}

public enum ConnectionCheckStatus
{
    Pass,
    Warn,
    Fail,
    Skipped,
}

/// <param name="Name">Check name of E02 §5.5, for example <c>selectOnAi</c>.</param>
/// <param name="Status">Result of the check.</param>
/// <param name="Detail">Plain text for the operator, without host, login or SQL Server message; may be empty.</param>
/// <param name="DurationMs">Time the check took.</param>
public sealed record ConnectionCheck(string Name, ConnectionCheckStatus Status, string Detail, long DurationMs);

/// <param name="Overall"><c>Fail</c> when any check failed, else <c>Warn</c> when any warned, else <c>Pass</c>.</param>
/// <param name="Checks">All checks in the order of E02 §5.5.</param>
/// <param name="ServerVersion">Product version; null when there was no connection.</param>
/// <param name="Edition">SQL Server edition; null when there was no connection.</param>
/// <param name="DurationMs">Time of the whole test.</param>
public sealed record ConnectionTestReport(
    ConnectionCheckStatus Overall, IReadOnlyList<ConnectionCheck> Checks, string? ServerVersion, string? Edition, long DurationMs)
{
    /// <summary>Time of the test; set on a stored report.</summary>
    public DateTimeOffset? AtUtc { get; init; }

    /// <summary>Actor who ran the test; set on a stored report.</summary>
    public string? RunBy { get; init; }
}

/// <summary>
/// The database objects the report catalogue uses, for check 8 of the connection test. Without any the check warns
/// "catalogue not loaded".
/// </summary>
public interface IReferencedObjects
{
    /// <exception cref="InvalidOperationException">The catalogue files are wrong; the message names the file.</exception>
    IReadOnlyList<ReferencedObject> GetReferencedObjects();
}

/// <param name="Schema">Schema name without brackets, for example <c>ai</c>.</param>
/// <param name="Name">Object name without brackets.</param>
/// <param name="IsProcedure">True when the agent executes it, false when it selects from it.</param>
public sealed record ReferencedObject(string Schema, string Name, bool IsProcedure = false);
