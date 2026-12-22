using System.Net;
using Microsoft.Extensions.Options;

namespace Colorfly.Agent.Api.Chat;

/// <summary>Section <c>Api</c> (E03 §7).</summary>
public sealed class ChatApiOptions
{
    public const string Section = "Api";

    /// <summary>Largest request body (BR-API-E03-14). Part of the contract, so it cannot be set.</summary>
    public const int MaxBodyBytes = 65_536;

    /// <summary>Longest question in code points (BR-API-E03-14). Part of the contract, so it cannot be set.</summary>
    public const int MaxMessageChars = 2_000;

    public LimitOptions Limits { get; set; } = new();

    public AuthFailureOptions AuthFailure { get; set; } = new();

    /// <summary>Time between two heartbeats on an open stream.</summary>
    public int HeartbeatSeconds { get; set; } = 15;

    /// <summary>How often this instance looks for cancel requests that reached another instance.</summary>
    public int CancelPollMilliseconds { get; set; } = 500;

    /// <summary>How long the instance of a running run may be silent before the run counts as lost.</summary>
    public int OrphanRunMinutes { get; set; } = 5;

    /// <summary>
    /// Addresses or networks (CIDR) of the reverse proxies. <c>X-Forwarded-For</c> counts only when the connection comes
    /// from one of them.
    /// </summary>
    public IList<string> TrustedProxies { get; init; } = [];

    /// <summary>
    /// Sends <c>colorfly.runStats</c> before the terminal event (BR-API-E03-30). Unset, it is on in Development and Staging.
    /// Production never sends it: see <see cref="RunStatsSetting"/>.
    /// </summary>
    public bool? EmitRunStats { get; set; }

    /// <summary>CORS for browser clients of other origins (E03 §5.10, FR-API-020); off without origins.</summary>
    public ApiCorsOptions Cors { get; set; } = new();
}

/// <summary>CORS of the <c>/v1</c> API (E03 §5.10).</summary>
public sealed class ApiCorsOptions
{
    public static readonly string[] Methods = ["GET", "POST", "DELETE"];

    public static readonly string[] AllowedHeaders =
    [
        "Authorization", "Content-Type", "Accept", "X-Colorfly-Tenant", "X-Colorfly-User", "X-Colorfly-Role", "X-Colorfly-Client", "X-Request-Id",
    ];

    public static readonly string[] ExposedHeaders = ["Retry-After", "X-Colorfly-Run-Id", "X-Colorfly-Api-Version", "X-Request-Id"];

    /// <summary>Exact origins such as <c>https://portal.example.in</c>; no wildcard.</summary>
    public IList<string> AllowedOrigins { get; init; } = [];

    /// <summary>An origin is a scheme, a host and perhaps a port: no path, no wildcard.</summary>
    internal static bool IsOrigin(string value) =>
        !value.Contains('*', StringComparison.Ordinal)
        && Uri.TryCreate(value, UriKind.Absolute, out var uri)
        && uri.Scheme is "https" or "http"
        && string.Equals(value, uri.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase);
}

/// <summary>Limits per instance, for tenants without own values (BR-API-E03-10, BR-API-E03-11).</summary>
public sealed class LimitOptions
{
    public int TenantRunsPerMinute { get; set; } = 60;

    public int TenantConcurrentRuns { get; set; } = 10;

    public int UserRunsPerMinute { get; set; } = 10;

    public int UserConcurrentRuns { get; set; } = 2;

    public int RestCallsPerUserPerMinute { get; set; } = 120;
}

/// <summary>When failed logins block a client IP (BR-API-E03-13).</summary>
public sealed class AuthFailureOptions
{
    /// <summary>Failures an IP may have within a minute; one more blocks it.</summary>
    public int MaxPerMinutePerIp { get; set; } = 10;

    public int BlockMinutes { get; set; } = 15;
}

internal sealed class ChatApiOptionsValidator : IValidateOptions<ChatApiOptions>
{
    public ValidateOptionsResult Validate(string? name, ChatApiOptions options)
    {
        var errors = new List<string>();
        Check("Limits:TenantRunsPerMinute", options.Limits.TenantRunsPerMinute, 1, 600);
        Check("Limits:TenantConcurrentRuns", options.Limits.TenantConcurrentRuns, 1, 50);
        Check("Limits:UserRunsPerMinute", options.Limits.UserRunsPerMinute, 1, 60);
        Check("Limits:UserConcurrentRuns", options.Limits.UserConcurrentRuns, 1, 5);
        Check("Limits:RestCallsPerUserPerMinute", options.Limits.RestCallsPerUserPerMinute, 10, 600);
        Check("AuthFailure:MaxPerMinutePerIp", options.AuthFailure.MaxPerMinutePerIp, 3, 100);
        Check("AuthFailure:BlockMinutes", options.AuthFailure.BlockMinutes, 1, 1440);
        Check("HeartbeatSeconds", options.HeartbeatSeconds, 5, 30);
        Check("CancelPollMilliseconds", options.CancelPollMilliseconds, 100, 1000);
        Check("OrphanRunMinutes", options.OrphanRunMinutes, 1, 60);
        for (var i = 0; i < options.TrustedProxies.Count; i++)
        {
            // A prefix of 0 would trust everybody, and every client could then choose its own address.
            if (ClientAddress.ParseNetwork(options.TrustedProxies[i]) is not { PrefixLength: > 0 })
            {
                errors.Add($"{ChatApiOptions.Section}:TrustedProxies:{i} must be an IP address or a network such as 10.0.0.0/24.");
            }
        }

        for (var i = 0; i < options.Cors.AllowedOrigins.Count; i++)
        {
            if (!ApiCorsOptions.IsOrigin(options.Cors.AllowedOrigins[i]))
            {
                errors.Add($"{ChatApiOptions.Section}:Cors:AllowedOrigins:{i} must be an exact origin such as https://portal.example.in, without a wildcard or a path.");
            }
        }

        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);

        void Check(string setting, int value, int min, int max)
        {
            if (value < min || value > max)
            {
                errors.Add($"{ChatApiOptions.Section}:{setting} must be from {min} to {max}.");
            }
        }
    }
}
