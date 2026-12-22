using Colorfly.Agent.Core.Runs;
using Colorfly.Agent.Core.Tenancy;
using Colorfly.Agent.Core.Users;
using Microsoft.AspNetCore.Http.Features;

namespace Colorfly.Agent.Api.Chat;

/// <summary>
/// Authenticates the tenant and checks the user headers before every <c>/v1</c> endpoint (E03 §3.1 steps 3-5). The
/// endpoint finds the caller with <see cref="CallerExtensions.GetCaller"/>.
/// </summary>
/// <remarks>
/// Every failure gives the same answer after the same work (BR-API-E03-03). That includes a missing header, and the user
/// headers are only checked afterwards: otherwise a caller without a secret would get different answers.
/// </remarks>
internal sealed partial class AuthenticationFilter(
    ITenantRegistry registry,
    ISecretVerifier verifier,
    ClientAddress addresses,
    LoginGuard guard,
    SecurityEvents events,
    IUserGate users,
    ChatTelemetry telemetry,
    ILogger<AuthenticationFilter> logger) : IEndpointFilter
{
    public const string TenantHeader = "X-Colorfly-Tenant";
    private const string BearerPrefix = "Bearer ";

    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        TenantUserContext? caller;
        ApiError? error;
        using (telemetry.StartSpan("agui.auth"))
        {
            (caller, error) = Authenticate(http);
            if (caller is not null)
            {
                http.Features.Set(caller);
                error = await CheckUserAsync(caller, http.RequestAborted);
            }
        }

        if (caller is null || error is not null)
        {
            await error!.WriteAsync(http);
            return Results.Empty;
        }

        using (logger.BeginScope(new Dictionary<string, object> { ["TenantId"] = caller.TenantId }))
        {
            return await next(context);
        }
    }

    /// <summary>Asks the database every time, so that blocking a user takes effect with the next request.</summary>
    private async Task<ApiError?> CheckUserAsync(TenantUserContext caller, CancellationToken ct)
    {
        try
        {
            if (!await users.IsBlockedAsync(caller, ct))
            {
                return null;
            }
        }
        catch (RunStoreException ex)
        {
            LogNoUserStatus(ex.Message);
            return ApiError.Internal(auditId: null); // nothing works without this database anyway
        }

        events.UserBlocked(caller);
        return ApiError.UserBlocked;
    }

    private (TenantUserContext? Caller, ApiError? Error) Authenticate(HttpContext http)
    {
        if (registry.Generation == 0)
        {
            // Nobody can log in yet (E02 §3.5, 3a). That is our fault, so it must not count against the client.
            LogNoRegistry();
            return (null, ApiError.AuthFailed);
        }

        var headers = http.Request.Headers;
        var identifier = headers[TenantHeader] is [{ } sentIdentifier] ? sentIdentifier : string.Empty;
        var secret = headers.Authorization is [{ } authorization] && authorization.StartsWith(BearerPrefix, StringComparison.OrdinalIgnoreCase)
            ? authorization[BearerPrefix.Length..]
            : string.Empty;
        var wellFormed = TenantIdentifier.IsValid(identifier) & TenantSecret.IsValid(secret);

        registry.TryResolve(identifier, out var entry);
        var match = verifier.Verify(wellFormed ? secret : string.Empty, entry); // always, so that the time tells nothing
        var address = addresses.Of(http);
        var client = headers[UserHeaders.Client] is [{ } sentClient] ? sentClient : null;

        if (!wellFormed || entry is null || match == SecretCheckResult.None || entry.Status == TenantStatus.Deleted)
        {
            var reason = !wellFormed ? "malformed"
                : entry is null ? "unknown_id"
                : match == SecretCheckResult.None ? "bad_secret"
                : "deleted";
            telemetry.CountAuthFailure();
            events.AuthFailed(address, identifier, client, reason, entry?.TenantId);
            if (guard.ReportFailure(address, out var block))
            {
                events.IpBlocked(address, block);
                LogBlocked(block.Failures, block.Until);
            }

            return (null, ApiError.AuthFailed);
        }

        if (entry.Status != TenantStatus.Enabled)
        {
            events.TenantDisabled(address, identifier, client, entry.TenantId);
            return (null, ApiError.TenantDisabled);
        }

        var tenant = TenantContext.ForRequest(entry, match);
        var issues = UserHeaders.Read(headers, out var user, out var role, out var app);
        return issues.Count == 0 ? (new(tenant, user, role, app), null) : (null, ApiError.Invalid(issues));
    }

    [LoggerMessage(EventId = 3010, EventName = "api.ip_blocked", Level = LogLevel.Warning, Message = "A client IP is blocked until {until} after {failures} failed logins; the audit trail has the address")]
    private partial void LogBlocked(int failures, DateTimeOffset until);

    [LoggerMessage(EventId = 3011, EventName = "api.no_registry", Level = LogLevel.Error, Message = "A request was refused because the tenant registry is not loaded")]
    private partial void LogNoRegistry();

    [LoggerMessage(EventId = 3012, EventName = "api.no_user_status", Level = LogLevel.Error, Message = "A request was refused because the status of the user cannot be read: {reason}")]
    private partial void LogNoUserStatus(string reason);
}

internal static class CallerExtensions
{
    /// <summary>The tenant and user behind the request: the only source of both (FR-SEC-001).</summary>
    public static TenantUserContext GetCaller(this HttpContext http) => http.Features.GetRequiredFeature<TenantUserContext>();
}
