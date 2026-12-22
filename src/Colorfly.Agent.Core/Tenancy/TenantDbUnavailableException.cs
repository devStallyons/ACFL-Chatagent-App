namespace Colorfly.Agent.Core.Tenancy;

/// <summary>Why no connection was possible (E02 §5.4). For logs, audit and alerts, never for the client.</summary>
public enum TenantDbFailure
{
    CircuitOpen,
    ConnectFailed,
    LoginFailed,
    DbUnavailable,
    TlsFailed,
    TransportBroken,
    PoolExhausted,
    CredentialDecryptFailed,
}

/// <summary>
/// The tenant database cannot be used now; to the client always <c>TENANT_DB_UNAVAILABLE</c>. There is deliberately no
/// inner exception: the text of a SQL error names the server or the login, and whoever logs this exception would log it.
/// </summary>
public sealed class TenantDbUnavailableException(TenantDbFailure failure, int sqlErrorNumber = 0)
    : Exception($"The tenant database is not available: {CodeOf(failure)}.")
{
    public const string ErrorCode = "TENANT_DB_UNAVAILABLE";

    public TenantDbFailure Failure { get; } = failure;

    /// <summary>The reason as written in logs, metrics and audit, for example <c>circuit_open</c>.</summary>
    public string Reason => CodeOf(Failure);

    /// <summary>Error number of SQL Server or of the network; 0 when there is none.</summary>
    public int SqlErrorNumber { get; } = sqlErrorNumber;

    public static string CodeOf(TenantDbFailure failure) => failure switch
    {
        TenantDbFailure.CircuitOpen => "circuit_open",
        TenantDbFailure.ConnectFailed => "connect_failed",
        TenantDbFailure.LoginFailed => "login_failed",
        TenantDbFailure.DbUnavailable => "db_unavailable",
        TenantDbFailure.TlsFailed => "tls_failed",
        TenantDbFailure.TransportBroken => "transport_broken",
        TenantDbFailure.PoolExhausted => "pool_exhausted",
        TenantDbFailure.CredentialDecryptFailed => "credential_decrypt_failed",
        _ => throw new ArgumentOutOfRangeException(nameof(failure), failure, null),
    };
}
