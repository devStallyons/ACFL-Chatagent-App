using System.Text.Json;
using System.Text.RegularExpressions;

namespace Colorfly.TestClient.Relay;

/// <summary>An identity the tester may simulate: a USER_CODE and its portal role.</summary>
internal sealed record SimulatedIdentity(string UserCode, string Role, string Label);

/// <summary>A test tenant with its credentials. A class, so that no generated ToString prints the secret.</summary>
internal sealed class RelayTenant(
    string key,
    string displayName,
    string identifier,
    string secret,
    IReadOnlyList<SimulatedIdentity>? allowedIdentities,
    SignInSource? signIn = null)
{
    public string Key { get; } = key;

    public string DisplayName { get; } = displayName;

    /// <summary>Goes to the agent only, never to the browser or a log line.</summary>
    public string Identifier { get; } = identifier;

    /// <inheritdoc cref="Identifier"/>
    public string Secret { get; } = secret;

    public IReadOnlyList<SimulatedIdentity>? AllowedIdentities { get; } = allowedIdentities;

    /// <summary>The tenant's own sign-in database (a remote tenant); null for one of <c>TestClient:Login:Databases</c>.</summary>
    public SignInSource? SignIn { get; } = signIn;
}

/// <summary>Result of one read. <see cref="Problem"/> is set when the content is wrong; it quotes no value of the file.</summary>
internal sealed record TenantList(IReadOnlyList<RelayTenant> Tenants, string? Problem);

/// <summary>
/// Reads the tenants file (<c>.secrets/dev-tenants.json</c> in dev) on every use, so that tenants seeded after the
/// relay started work without a restart. A missing file means "no tenants yet", not an error.
/// </summary>
internal sealed partial class TenantFile(RelaySettings settings, ILogger<TenantFile> logger)
{
    private const int MaxTenants = 10;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private string? _lastState;

    public TenantList Read()
    {
        var (list, state) = Load();

        // One line per change, not one per request.
        if (Interlocked.Exchange(ref _lastState, state) != state)
        {
            if (list.Problem is not null)
            {
                RelayLog.TenantsInvalid(logger, settings.TenantsFile, list.Problem);
            }
            else if (list.Tenants.Count == 0)
            {
                RelayLog.NoTenants(logger, settings.TenantsFile, state);
            }
            else
            {
                RelayLog.TenantsLoaded(logger, list.Tenants.Count, state);
            }
        }

        return list;
    }

    private (TenantList List, string State) Load()
    {
        if (Directory.Exists(settings.TenantsFile))
        {
            return None("the path is a folder, delete it and seed the dev tenants again");
        }

        FileContent? content;
        try
        {
            var bytes = File.ReadAllBytes(settings.TenantsFile);
            if (bytes.Length == 0)
            {
                return None("the file is empty");
            }

            content = JsonSerializer.Deserialize<FileContent>(bytes, Json);
        }
        catch (Exception missing) when (missing is FileNotFoundException or DirectoryNotFoundException)
        {
            return None("the file does not exist yet");
        }
        catch (Exception unreadable) when (unreadable is IOException or UnauthorizedAccessException)
        {
            return Invalid("the file cannot be read by the relay user (uid 1654)");
        }
        catch (JsonException malformed)
        {
            // Position only: the exception message can quote the file.
            return Invalid($"not the expected JSON near line {malformed.LineNumber + 1}");
        }

        if (content?.Tenants is not { } entries)
        {
            return Invalid("the property \"tenants\" is missing");
        }

        if (entries.Count == 0)
        {
            return None("the file lists no tenant");
        }

        if (Validate(entries) is { } problem)
        {
            return Invalid(problem);
        }

        var tenants = entries.Select(ToTenant).ToList();
        return (new TenantList(tenants, null), string.Join(", ", tenants.Select(tenant => tenant.Key)));
    }

    private static (TenantList, string) None(string why) => (new TenantList([], null), why);

    private static (TenantList, string) Invalid(string why) => (new TenantList([], why), why);

    private static string? Validate(List<FileTenant?> entries)
    {
        if (entries.Count > MaxTenants)
        {
            return $"more than {MaxTenants} tenants";
        }

        for (var i = 0; i < entries.Count; i++)
        {
            if (Validate(entries[i]) is { } problem)
            {
                return $"tenants[{i}]: {problem}";
            }
        }

        if (entries.DistinctBy(entry => entry!.Key, StringComparer.Ordinal).Count() != entries.Count)
        {
            return "two tenants have the same key";
        }

        // These texts go to the browser, so none of them may contain a credential.
        var credentials = entries.SelectMany(entry => new[] { entry!.Identifier!, entry.Secret!, entry.SignIn?.Password })
            .OfType<string>().ToList();
        var shown = entries.SelectMany(entry => (entry!.AllowedIdentities ?? [])
            .SelectMany(identity => new[] { identity!.UserCode, identity.Label })
            .Append(entry.Key)
            .Append(entry.DisplayName));
        return shown.Any(text => text is not null && credentials.Any(credential => text.Contains(credential, StringComparison.OrdinalIgnoreCase)))
            ? "a key, name, user code or label contains an identifier or secret"
            : null;
    }

    private static string? Validate(FileTenant? entry) => entry switch
    {
        null => "must be an object",
        _ when !KeyPattern().IsMatch(entry.Key ?? string.Empty) => "key must be 1-40 characters of a-z, 0-9 and -",
        _ when entry.DisplayName is not { Length: >= 1 and <= 80 } => "displayName must be 1-80 characters",
        _ when !IdentifierPattern().IsMatch(entry.Identifier ?? string.Empty) => "identifier does not have the tenant identifier format",
        _ when !SecretPattern().IsMatch(entry.Secret ?? string.Empty) => "secret does not have the tenant secret format",
        _ when entry.AllowedIdentities?.Any(identity => !IsValid(identity)) == true => "allowedIdentities has an entry with a wrong userCode, role or label",
        { SignIn: { } signIn } when SignInOf(signIn, out var problem) is null => $"signIn: {problem}",
        _ => null,
    };

    private static SignInSource? SignInOf(FileSignIn signIn, out string? problem) => SignInSource.Create(
        signIn.Host, signIn.Port ?? 1433, signIn.Database, signIn.Username, signIn.Password, signIn.Encrypt ?? "Strict",
        signIn.TrustServerCertificate ?? false, out problem);

    private static bool IsValid(FileIdentity? identity) =>
        identity is not null
        && IdentityRules.IsUserCode(identity.UserCode)
        && IdentityRules.IsRole(identity.Role)
        && identity.Label is null or { Length: <= 80 };

    private static RelayTenant ToTenant(FileTenant? entry) => new(
        entry!.Key!,
        entry.DisplayName!,
        entry.Identifier!,
        entry.Secret!,
        entry.AllowedIdentities?
            .Select(identity => new SimulatedIdentity(identity!.UserCode!, identity.Role!, identity.Label ?? $"{identity.UserCode} ({identity.Role})"))
            .ToList(),
        entry.SignIn is { } signIn ? SignInOf(signIn, out _) : null);

    [GeneratedRegex(@"\A[a-z0-9][a-z0-9-]{0,39}\z")]
    private static partial Regex KeyPattern();

    [GeneratedRegex(@"\Atn_[0-9A-HJKMNP-TV-Z]{26}\z")]
    private static partial Regex IdentifierPattern();

    [GeneratedRegex(@"\Ask_[A-Za-z0-9_-]{43}\z")]
    private static partial Regex SecretPattern();

    private sealed class FileContent
    {
        public List<FileTenant?>? Tenants { get; init; }
    }

    private sealed class FileTenant
    {
        public string? Key { get; init; }

        public string? DisplayName { get; init; }

        public string? Identifier { get; init; }

        public string? Secret { get; init; }

        public List<FileIdentity?>? AllowedIdentities { get; init; }

        public FileSignIn? SignIn { get; init; }
    }

    private sealed class FileSignIn
    {
        public string? Host { get; init; }

        public int? Port { get; init; }

        public string? Database { get; init; }

        public string? Username { get; init; }

        public string? Password { get; init; }

        public string? Encrypt { get; init; }

        public bool? TrustServerCertificate { get; init; }
    }

    private sealed class FileIdentity
    {
        public string? UserCode { get; init; }

        public string? Role { get; init; }

        public string? Label { get; init; }
    }
}
