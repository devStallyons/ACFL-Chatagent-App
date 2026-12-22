using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;

namespace Colorfly.Agent.Core.Tenancy;

/// <summary>
/// Input rules of the tenant administration (BR-TEN-E02-01 to -05 and -14). Collects one error per wrong field. No message
/// contains the value: it could be a password typed into the wrong place.
/// </summary>
internal sealed partial class TenantRules
{
    private const int MaxHost = 253;

    private readonly List<FieldError> errors = [];

    /// <exception cref="TenantAdminException">At least one field was wrong.</exception>
    public void ThrowIfInvalid()
    {
        if (errors.Count > 0)
        {
            throw new TenantAdminException(TenantAdminError.ValidationFailed, "Nothing was changed.") { Fields = errors };
        }
    }

    public string Name(string? value)
    {
        var name = value?.Trim() ?? string.Empty;
        Check("name", name.Length is >= 1 and <= 100, "must have 1 to 100 characters");
        Check("name", !name.Any(char.IsControl), "must not contain control characters");
        return name;
    }

    /// <summary>The host as it is stored; an IPv6 address gets its shortest form in brackets.</summary>
    public string Host(string? value) => HostName("host", value);

    /// <summary>Null for an empty text: the name of the host is then expected in the certificate.</summary>
    public string? HostNameInCertificate(string? value) =>
        string.IsNullOrEmpty(value) ? null : HostName("hostNameInCertificate", value);

    public int Port(int value)
    {
        Check("port", value is >= 1 and <= 65535, "must be from 1 to 65535");
        return value;
    }

    public string Database(string? value) => SqlName("database", value);

    public string Username(string? value)
    {
        var username = SqlName("username", value);
        Check("username", !username.Equals("sa", StringComparison.OrdinalIgnoreCase), "must not be sa; use a read-only login");
        return username;
    }

    public SensitiveText Password(SensitiveText? value)
    {
        Check("password", value?.Reveal().Length is >= 1 and <= 128, "must have 1 to 128 characters");
        return value ?? new(string.Empty);
    }

    public SqlEncryptMode Encrypt(SqlEncryptMode value)
    {
        Check("encrypt", Enum.IsDefined(value), "must be Strict or Mandatory");
        return value;
    }

    /// <summary>Under Strict SqlClient checks the certificate whatever the setting says, so the pair would only mislead.</summary>
    public void TrustServerCertificate(bool trust, SqlEncryptMode encrypt) =>
        Check("trustServerCertificate", !trust || encrypt == SqlEncryptMode.Mandatory, "needs encrypt Mandatory; Strict always checks the certificate");

    public string? Reason(string? value)
    {
        var reason = value?.Trim();
        Check("reason", reason is null or { Length: <= 200 }, "must have at most 200 characters");
        Check("reason", reason?.Any(char.IsControl) != true, "must not contain control characters");
        return string.IsNullOrEmpty(reason) ? null : reason;
    }

    public int GraceDays(int value)
    {
        Check("graceDays", value is >= 0 and <= 30, "must be from 0 to 30");
        return value;
    }

    public decimal MonthlyBudget(decimal value)
    {
        Check("budget", value is >= 0 and <= 100_000 && decimal.Round(value, 2) == value, "must be from 0 to 100000 USD, with at most 2 decimals");
        return value;
    }

    /// <summary>Null for an empty text.</summary>
    public string? EvalSnapshot(string value)
    {
        Check("evalSnapshot", value.Length <= 64 && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_'), "must have at most 64 characters of A-Z a-z 0-9 . _ -");
        return value.Length == 0 ? null : value;
    }

    public TimeSpan TestBudget(TimeSpan value)
    {
        Check("timeout", value >= TimeSpan.FromSeconds(5) && value <= TimeSpan.FromSeconds(60), "must be from 5 to 60 seconds");
        return value;
    }

    public void Confirmation(string? value, string identifier) =>
        Check("confirm", value == identifier, "must be the identifier of the tenant again");

    public void Actor(Actor? value) => Check(
        "actor",
        value?.Name is { Length: >= 1 and <= 128 } name && !string.IsNullOrWhiteSpace(name) && name.All(c => c is >= ' ' and <= '~'),
        "must have 1 to 128 printable ASCII characters");

    private string HostName(string field, string? value)
    {
        var host = value ?? string.Empty;
        var literal = host is ['[', .. var inner, ']'] ? inner : host;
        if (literal.Contains(':', StringComparison.Ordinal)
            && !literal.Contains('%', StringComparison.Ordinal)
            && IPAddress.TryParse(literal, out var address)
            && address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            return $"[{address}]";
        }

        // Digits and dots only: a full IPv4 address. Short forms such as 10.1 would name the same host in a second way.
        var valid = host.Length > 0 && host.All(c => char.IsAsciiDigit(c) || c == '.')
            ? IPAddress.TryParse(host, out var v4) && v4.ToString() == host
            : host.Length <= MaxHost && DnsName().IsMatch(host);
        Check(field, valid, string.Create(
            CultureInfo.InvariantCulture,
            $"must be a DNS name of at most {MaxHost} characters or an IP address, without port or instance name"));
        return host;
    }

    private string SqlName(string field, string? value)
    {
        var name = value ?? string.Empty;
        Check(field, name.Length is >= 1 and <= 128, "must have 1 to 128 characters");
        Check(
            field,
            !name.Any(c => c is ';' or '=' || char.IsControl(c)) && name.Trim().Length == name.Length,
            "must not contain ; or = or control characters, or start or end with a space");
        return name;
    }

    private void Check(string field, bool valid, string message)
    {
        if (!valid && errors.TrueForAll(e => e.Field != field))
        {
            errors.Add(new(field, message));
        }
    }

    [GeneratedRegex(@"^(?!-)[A-Za-z0-9-]{1,63}(?<!-)(\.(?!-)[A-Za-z0-9-]{1,63}(?<!-))*\z", RegexOptions.CultureInvariant)]
    private static partial Regex DnsName();
}
