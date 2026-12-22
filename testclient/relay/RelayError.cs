namespace Colorfly.TestClient.Relay;

/// <summary>
/// An error of the relay itself, sent in the E03 envelope with a <c>RELAY_</c> code (E03 sections 5.8 and 5.11.7).
/// </summary>
internal sealed record RelayError(int Status, string Code, string Message)
{
    public static readonly RelayError NotFound = new(404, "RELAY_NOT_FOUND", "The test relay does not forward this path.");

    public static readonly RelayError UnknownTenant = new(400, "RELAY_UNKNOWN_TENANT", "This tenant key is not configured in the test relay.");

    public static readonly RelayError NoTenants = new(400, "RELAY_UNKNOWN_TENANT", "The test relay has no tenants yet. Seed the dev tenants first.");

    public static readonly RelayError BadIdentity = new(400, "RELAY_BAD_IDENTITY", "The USER_CODE, portal role or client type is not valid.");

    public static readonly RelayError IdentityNotAllowed = new(403, "RELAY_IDENTITY_NOT_ALLOWED", "This identity is not on the allow-list of the tenant.");

    public static readonly RelayError BadRequest = new(400, "RELAY_BAD_REQUEST", "The request could not be read.");

    public static readonly RelayError NoAgentControl = new(
        409, "RELAY_NO_AGENT_CONTROL", "The agent was not started with scripts/dev/run-agent.sh, so the test page cannot restart it.");

    public static readonly RelayError PayloadTooLarge = new(413, "RELAY_PAYLOAD_TOO_LARGE", "The request is larger than the test relay accepts.");

    public static readonly RelayError UpstreamUnavailable = new(502, "RELAY_UPSTREAM_UNAVAILABLE", "The agent is not reachable from the test relay.");

    public static readonly RelayError UpstreamTimeout = new(504, "RELAY_UPSTREAM_TIMEOUT", "The agent did not answer in time.");

    public static readonly RelayError Internal = new(500, "RELAY_INTERNAL", "The test relay failed. See its log for this request id.");

    public static readonly RelayError LoginFailed = new(401, "RELAY_LOGIN_FAILED", "The email address or password is wrong.");

    public static readonly RelayError LoginThrottled = new(
        429, "RELAY_LOGIN_THROTTLED", "Too many wrong passwords for this account. Wait 15 minutes and try again.");

    public static readonly RelayError LoginUnavailable = new(
        503, "RELAY_LOGIN_UNAVAILABLE", "Sign-in is not set up for this tenant, or its database cannot be reached.");

    public static readonly RelayError NotSignedIn = new(401, "RELAY_NOT_SIGNED_IN", "Nobody is signed in.");

    public static RelayError RoleNotSupported(string? portalRole) =>
        new(403, "RELAY_ROLE_NOT_SUPPORTED", $"The portal role '{portalRole?.Trim()}' cannot use the agent yet.");

    public static RelayError ConfigInvalid(string problem) =>
        new(500, "RELAY_CONFIG_INVALID", $"The tenants file of the test relay is not valid: {problem}.");

    public Task WriteAsync(HttpContext context)
    {
        context.Response.StatusCode = Status;
        context.Response.Headers.CacheControl = "no-store";
        return context.Response.WriteAsJsonAsync(
            new { error = new { code = Code, message = Message, auditId = (string?)null, details = Array.Empty<object>() } },
            context.RequestAborted);
    }
}
