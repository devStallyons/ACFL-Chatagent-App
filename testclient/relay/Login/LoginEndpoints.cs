using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace Colorfly.TestClient.Relay;

/// <summary>
/// Sign-in with the email address and password of <c>TBL_USER_MAS</c>, so a tester chats as a real portal user with
/// that user's role (Development only). After it, the agent calls of this browser carry the signed-in identity.
/// </summary>
internal static class LoginEndpoints
{
    private const int MaxPasswordLength = 128;

    public static void MapLogin(this WebApplication app)
    {
        app.MapPost("/relay/login", LoginAsync);
        app.MapGet("/relay/session", GetSession);
        app.MapPost("/relay/logout", Logout);
    }

    private static async Task LoginAsync(
        HttpContext context,
        TenantFile file,
        UserDirectory directory,
        LoginThrottle throttle,
        SessionCookie cookie,
        ILogger<UserDirectory> logger)
    {
        var audit = RequestAudit.Of(context);
        audit.Path = "/relay/login";

        // A form of another site cannot send this content type, so it cannot sign the browser in either.
        if (!context.Request.HasJsonContentType() || await ReadAsync(context) is not { } input)
        {
            await RelayError.BadRequest.WriteAsync(context);
            return;
        }

        var list = file.Read();
        if (list.Problem is not null)
        {
            await RelayError.ConfigInvalid(list.Problem).WriteAsync(context);
            return;
        }

        if (list.Tenants.FirstOrDefault(candidate => candidate.Key == input.Tenant) is not { } tenant)
        {
            await (list.Tenants.Count == 0 ? RelayError.NoTenants : RelayError.UnknownTenant).WriteAsync(context);
            return;
        }

        audit.TenantKey = tenant.Key;
        if (!directory.Serves(tenant))
        {
            await RelayError.LoginUnavailable.WriteAsync(context);
            return;
        }

        // Counted before the password is checked, so guesses sent together cannot pass the limit.
        if (!throttle.TryStart(tenant.Key, input.Email))
        {
            RelayLog.LoginFailed(logger, tenant.Key, "throttled");
            await RelayError.LoginThrottled.WriteAsync(context);
            return;
        }

        IReadOnlyList<DirectoryUser> users;
        try
        {
            users = await directory.FindByEmailAsync(tenant, input.Email, context.RequestAborted);
        }
        catch (SqlException failure)
        {
            RelayLog.LoginUnavailable(logger, tenant.Key, failure.Number);
            await RelayError.LoginUnavailable.WriteAsync(context);
            return;
        }

        // Two active users with one address: nobody can tell which one is meant, so neither signs in.
        var user = users.Count == 1 ? users[0] : null;
        if (!LoginRules.PasswordMatches(user?.Password, input.Password) || user is null)
        {
            RelayLog.LoginFailed(logger, tenant.Key, users.Count > 1 ? "email_not_unique" : "wrong_email_or_password");
            await RelayError.LoginFailed.WriteAsync(context);
            return;
        }

        throttle.Succeeded(tenant.Key, input.Email);
        var role = LoginRules.AgentRole(user.PortalRole);
        if (role is null || !IdentityRules.IsUserCode(user.UserCode))
        {
            RelayLog.LoginFailed(logger, tenant.Key, role is null ? "role_not_supported" : "user_code_not_valid");
            await (role is null ? RelayError.RoleNotSupported(user.PortalRole) : RelayError.BadIdentity).WriteAsync(context);
            return;
        }

        var session = new RelaySession(tenant.Key, user.UserCode, role, string.IsNullOrWhiteSpace(user.Name) ? user.UserCode : user.Name.Trim());
        cookie.Issue(context, session);
        audit.UserCode = session.UserCode;
        audit.Role = session.Role;
        RelayLog.LoginSucceeded(logger, tenant.Key, session.UserCode, session.Role);

        context.Response.Headers.CacheControl = "no-store";
        await context.Response.WriteAsJsonAsync(Describe(session, tenant, user.PortalRole), context.RequestAborted);
    }

    private static async Task GetSession(HttpContext context, TenantFile file, SessionCookie cookie)
    {
        RequestAudit.Of(context).Path = "/relay/session";
        var session = cookie.Read(context);
        var tenant = session is null ? null : file.Read().Tenants.FirstOrDefault(candidate => candidate.Key == session.TenantKey);
        if (session is null || tenant is null)
        {
            await RelayError.NotSignedIn.WriteAsync(context);
            return;
        }

        context.Response.Headers.CacheControl = "no-store";
        await context.Response.WriteAsJsonAsync(Describe(session, tenant, portalRole: null), context.RequestAborted);
    }

    private static IResult Logout(HttpContext context)
    {
        RequestAudit.Of(context).Path = "/relay/logout";
        SessionCookie.Clear(context);
        return Results.NoContent();
    }

    private static object Describe(RelaySession session, RelayTenant tenant, string? portalRole) => new
    {
        tenant = tenant.Key,
        tenantName = tenant.DisplayName,
        userCode = session.UserCode,
        name = session.Name,
        role = session.Role,
        portalRole = portalRole?.Trim(),
    };

    private sealed record LoginInput(string Tenant, string Email, string Password);

    /// <summary>The three strings, or null. The password is never logged or echoed.</summary>
    private static async Task<LoginInput?> ReadAsync(HttpContext context)
    {
        try
        {
            using var body = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted);
            var root = body.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var tenant = Text(root, "tenant");
            var email = LoginRules.NormalizeEmail(Text(root, "email"));
            var password = Text(root, "password");
            return tenant is { Length: > 0 } && email is not null && password is { Length: > 0 and <= MaxPasswordLength }
                ? new LoginInput(tenant, email, password)
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Text(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
