using System.Globalization;
using System.Text.RegularExpressions;

namespace Colorfly.TestClient.Relay;

/// <summary>A setting that must stop the relay before it opens a port.</summary>
internal sealed class RelayStartupException(string eventName, string message) : Exception(message)
{
    public string EventName { get; } = eventName;
}

/// <summary>The <c>TestClient:*</c> settings, checked once at start (E03 section 7, BR-API-E03-23).</summary>
internal sealed partial class RelaySettings
{
    internal const string Development = "Development";
    private const string Staging = "Staging";

    private const string RefusedEnvironment = "testclient.refused_environment";
    private const string InvalidSetting = "testclient.invalid_setting";

    private RelaySettings(
        string environment,
        Uri agentBaseUrl,
        TimeSpan runTimeout,
        string tenantsFile,
        string? agentControlDirectory,
        string? loginConnectionString,
        IReadOnlyDictionary<string, string> loginDatabases)
    {
        Environment = environment;
        AgentBaseUrl = agentBaseUrl;
        RunTimeout = runTimeout;
        TenantsFile = tenantsFile;
        AgentControlDirectory = agentControlDirectory;
        LoginConnectionString = loginConnectionString;
        LoginDatabases = loginDatabases;
    }

    public string Environment { get; }

    public Uri AgentBaseUrl { get; }

    public TimeSpan RunTimeout { get; }

    public string TenantsFile { get; }

    /// <summary>Folder shared with <c>scripts/dev/run-agent.sh</c>; null when the agent cannot be restarted from here. Development only.</summary>
    public string? AgentControlDirectory { get; }

    /// <summary>
    /// SQL Server connection without a database, for the sign-in against <c>TBL_USER_MAS</c>; null turns the sign-in
    /// off. Development only.
    /// </summary>
    public string? LoginConnectionString { get; }

    /// <summary>Tenant key to the database that holds its <c>TBL_USER_MAS</c>. A tenant not listed cannot sign in.</summary>
    public IReadOnlyDictionary<string, string> LoginDatabases { get; }

    /// <summary>Only Development accepts identities that are not in the tenants file (BR-API-E03-27).</summary>
    public bool AllowsFreeIdentity => Environment == Development;

    /// <exception cref="RelayStartupException">The relay must not run with these settings.</exception>
    public static RelaySettings Read(IConfiguration configuration, IHostEnvironment host)
    {
        var section = configuration.GetSection("TestClient");
        var environment = ReadEnvironment(section["Environment"], host);
        var agentBaseUrl = ReadAgentBaseUrl(section["AgentBaseUrl"], environment);
        RefuseForbiddenHost(agentBaseUrl, ReadForbiddenHosts(section.GetSection("ForbiddenAgentHosts")), environment);

        var (loginConnectionString, loginDatabases) = ReadLogin(section.GetSection("Login"), environment);

        return new RelaySettings(
            environment,
            agentBaseUrl,
            ReadRunTimeout(section["RunTimeoutSeconds"]),
            section["TenantsFile"] ?? "/run/secrets/testclient-tenants.json",
            environment == Development && section["AgentControlDirectory"] is { Length: > 0 } directory ? directory : null,
            loginConnectionString,
            loginDatabases);
    }

    /// <summary><c>Login:ConnectionString</c> and <c>Login:Databases:&lt;tenant key&gt;</c>. The portal passwords never leave Development.</summary>
    private static (string?, IReadOnlyDictionary<string, string>) ReadLogin(IConfigurationSection section, string environment)
    {
        var connectionString = section["ConnectionString"] is { Length: > 0 } value ? value : null;
        if (connectionString is null)
        {
            return (null, new Dictionary<string, string>());
        }

        if (environment != Development)
        {
            throw new RelayStartupException(RefusedEnvironment, "TestClient:Login is for Development only.");
        }

        var databases = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var child in section.GetSection("Databases").GetChildren())
        {
            if (child.Value is not { } database || !DatabaseNamePattern().IsMatch(database))
            {
                throw new RelayStartupException(InvalidSetting, "TestClient:Login:Databases holds a value that is not a database name.");
            }

            databases[child.Key] = database;
        }

        return (connectionString, databases);
    }

    [GeneratedRegex(@"\A[A-Za-z0-9_]{1,128}\z")]
    private static partial Regex DatabaseNamePattern();

    private static string ReadEnvironment(string? configured, IHostEnvironment host)
    {
        if (host.IsProduction())
        {
            throw new RelayStartupException(RefusedEnvironment, "ASPNETCORE_ENVIRONMENT is Production or not set.");
        }

        var environment = new[] { Development, Staging }
            .FirstOrDefault(name => name.Equals(configured ?? Development, StringComparison.OrdinalIgnoreCase))
            ?? throw new RelayStartupException(RefusedEnvironment, "TestClient:Environment must be Development or Staging.");

        // Otherwise a staging host that forgets TestClient:Environment would accept any identity.
        return host.IsEnvironment(environment)
            ? environment
            : throw new RelayStartupException(RefusedEnvironment, "ASPNETCORE_ENVIRONMENT and TestClient:Environment differ.");
    }

    private static Uri ReadAgentBaseUrl(string? configured, string environment)
    {
        if (configured is null && environment == Development)
        {
            configured = "http://dev:8080";
        }

        // The value is not repeated in the message: it could carry credentials.
        return Uri.TryCreate(configured, UriKind.Absolute, out var url)
            && (url.Scheme == Uri.UriSchemeHttp || url.Scheme == Uri.UriSchemeHttps)
            && url.UserInfo.Length == 0
            && url.PathAndQuery == "/"
            && url.Fragment.Length == 0
                ? url
                : throw new RelayStartupException(InvalidSetting, "TestClient:AgentBaseUrl must be http(s)://host[:port] without path or credentials.");
    }

    /// <summary>A list (<c>ForbiddenAgentHosts:0</c>, ...) or one comma-separated value.</summary>
    private static string[] ReadForbiddenHosts(IConfigurationSection section) =>
        [.. section.GetChildren().Select(child => child.Value)
            .Append(section.Value)
            .SelectMany(value => (value ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))];

    private static void RefuseForbiddenHost(Uri agent, string[] forbidden, string environment)
    {
        if (environment == Staging && forbidden.Length == 0)
        {
            throw new RelayStartupException(RefusedEnvironment, "TestClient:ForbiddenAgentHosts must name the production hosts in Staging.");
        }

        if (forbidden.Any(entry => Matches(entry, agent.IdnHost.TrimEnd('.'))))
        {
            throw new RelayStartupException(RefusedEnvironment, "TestClient:AgentBaseUrl points at a host of TestClient:ForbiddenAgentHosts.");
        }
    }

    /// <summary>An entry is a host, a URL, or <c>*.domain</c> for every host below a domain.</summary>
    private static bool Matches(string entry, string host)
    {
        var wildcard = entry.StartsWith("*.", StringComparison.Ordinal);
        var name = wildcard ? entry[2..] : entry;
        if (!Uri.TryCreate(name.Contains("://", StringComparison.Ordinal) ? name : "http://" + name, UriKind.Absolute, out var parsed))
        {
            throw new RelayStartupException(InvalidSetting, "TestClient:ForbiddenAgentHosts contains an entry that is not a host name.");
        }

        var forbidden = parsed.IdnHost.TrimEnd('.');
        return wildcard
            ? host.EndsWith("." + forbidden, StringComparison.OrdinalIgnoreCase)
            : host.Equals(forbidden, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Default: the agent's run deadline of 120 s plus 30 s (BR-API-E03-25).</summary>
    private static TimeSpan ReadRunTimeout(string? configured)
    {
        if (configured is null)
        {
            return TimeSpan.FromSeconds(150);
        }

        return int.TryParse(configured, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) && seconds is >= 30 and <= 600
            ? TimeSpan.FromSeconds(seconds)
            : throw new RelayStartupException(InvalidSetting, "TestClient:RunTimeoutSeconds must be a whole number from 30 to 600.");
    }
}
