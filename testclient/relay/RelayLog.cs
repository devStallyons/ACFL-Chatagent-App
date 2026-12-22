namespace Colorfly.TestClient.Relay;

/// <summary>Every line the relay writes. None takes a body, a header or a credential (E03 section 5.11.7).</summary>
internal static partial class RelayLog
{
    public static void AddRelayLogging(this ILoggingBuilder logging)
    {
        logging.ClearProviders();
        logging.SetMinimumLevel(LogLevel.Information);
        logging.AddFilter("Microsoft", LogLevel.Warning);
        logging.AddJsonConsole(console =>
        {
            console.UseUtcTimestamp = true;
            console.TimestampFormat = "yyyy-MM-ddTHH:mm:ss.fffZ";
        });
    }

    [LoggerMessage(1, LogLevel.Critical, "{EventName}: {Reason} The relay stops.")]
    public static partial void Refused(ILogger logger, string eventName, string reason);

    [LoggerMessage(2, LogLevel.Information, "testclient.started: environment {Environment}, agent {Agent}.")]
    public static partial void Started(ILogger logger, string environment, string agent);

    [LoggerMessage(3, LogLevel.Information, "testclient.tenants_loaded: {Count} tenant(s): {Keys}.")]
    public static partial void TenantsLoaded(ILogger logger, int count, string keys);

    [LoggerMessage(4, LogLevel.Warning,
        "testclient.no_tenants: the relay runs without tenants, {File}: {Reason}. Seed the dev tenants into .secrets/dev-tenants.json and reload the page.")]
    public static partial void NoTenants(ILogger logger, string file, string reason);

    [LoggerMessage(5, LogLevel.Error, "testclient.tenants_invalid: {File}: {Problem}.")]
    public static partial void TenantsInvalid(ILogger logger, string file, string problem);

    [LoggerMessage(6, LogLevel.Information,
        "testclient.request: {Method} {Path} tenant={TenantKey} user={UserCode} role={Role} status={Status} durationMs={DurationMs} outcome={Outcome} requestId={RequestId}")]
    public static partial void Request(
        ILogger logger,
        string method,
        string path,
        string? tenantKey,
        string? userCode,
        string? role,
        int status,
        long durationMs,
        string outcome,
        string requestId);

    [LoggerMessage(8, LogLevel.Information, "testclient.agent_restart: model {Model} requestId={RequestId}")]
    public static partial void AgentRestart(ILogger logger, string model, string requestId);

    [LoggerMessage(9, LogLevel.Information, "testclient.login_succeeded: tenant {Tenant} user {UserCode} role {Role}.")]
    public static partial void LoginSucceeded(ILogger logger, string tenant, string userCode, string role);

    // The email address is not logged: it is personal data, and a typo in it can be someone else's address.
    [LoggerMessage(10, LogLevel.Warning, "testclient.login_failed: tenant {Tenant} reason {Reason}.")]
    public static partial void LoginFailed(ILogger logger, string tenant, string reason);

    [LoggerMessage(11, LogLevel.Error, "testclient.login_unavailable: tenant {Tenant} sql error {SqlError}.")]
    public static partial void LoginUnavailable(ILogger logger, string tenant, int sqlError);

    [LoggerMessage(7, LogLevel.Error, "testclient.request_failed: {ExceptionType} requestId={RequestId}")]
    public static partial void RequestFailed(ILogger logger, string exceptionType, string requestId);
}
