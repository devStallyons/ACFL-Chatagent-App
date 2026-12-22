using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;

namespace Colorfly.TestClient.Relay;

/// <summary>Who signed in. The relay sends these values to the agent in place of the browser's X-Relay-* headers.</summary>
internal sealed record RelaySession(string TenantKey, string UserCode, string Role, string Name);

/// <summary>
/// The signed-in user in an encrypted, HttpOnly cookie. The keys live in memory only: a restart of the relay signs
/// everybody out, which is fine for a test tool.
/// </summary>
internal sealed class SessionCookie(IDataProtectionProvider protection, TimeProvider time)
{
    public const string CookieName = "colorfly_relay_session";

    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(8);

    private readonly IDataProtector _protector = protection.CreateProtector("Colorfly.TestClient.Relay.Session.v1");

    public string Protect(RelaySession session) =>
        _protector.Protect(JsonSerializer.Serialize(new Payload(session, time.GetUtcNow() + Lifetime)));

    public RelaySession? Unprotect(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return null;
        }

        try
        {
            var payload = JsonSerializer.Deserialize<Payload>(_protector.Unprotect(value));
            return payload?.Session is { } session && payload.ExpiresAt > time.GetUtcNow() ? session : null;
        }
        catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException or JsonException or FormatException)
        {
            return null;
        }
    }

    public RelaySession? Read(HttpContext context) => Unprotect(context.Request.Cookies[CookieName]);

    public void Issue(HttpContext context, RelaySession session) =>
        context.Response.Cookies.Append(CookieName, Protect(session), Options(context, Lifetime));

    public static void Clear(HttpContext context) => context.Response.Cookies.Delete(CookieName, Options(context, null));

    /// <summary>SameSite Strict: another site cannot make the browser send the cookie along.</summary>
    private static CookieOptions Options(HttpContext context, TimeSpan? maxAge) => new()
    {
        HttpOnly = true,
        SameSite = SameSiteMode.Strict,
        Secure = context.Request.IsHttps,
        Path = "/relay",
        MaxAge = maxAge,
        IsEssential = true,
    };

    private sealed record Payload(RelaySession Session, DateTimeOffset ExpiresAt);
}
