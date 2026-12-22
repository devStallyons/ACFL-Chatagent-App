using System.Text.Json;
using System.Text.RegularExpressions;

namespace Colorfly.TestClient.Relay;

/// <summary>One agent path the relay forwards. <c>{id}</c> is its only variable part.</summary>
internal sealed record AgentRoute(HttpMethod Method, string Path)
{
    public string Accept { get; init; } = "application/json";

    public bool HasBody { get; init; }

    /// <summary>The body is multipart/form-data and goes on with the browser's boundary; otherwise it is JSON.</summary>
    public bool Multipart { get; init; }

    /// <summary>Largest body of this route; more is 413.</summary>
    public long MaxBodyBytes { get; init; } = AgentForwarder.MaxBodyBytes;

    /// <summary>Query parameters that are passed on; any other is dropped.</summary>
    public IReadOnlyList<string> Query { get; init; } = [];
}

/// <summary>The allow-list of E03 section 5.11.7. Everything else is 404, including /admin, /health and /f.</summary>
internal static partial class RelayEndpoints
{
    private static readonly AgentRoute[] Routes =
    [
        new(HttpMethod.Post, "/v1/agent/runs") { Accept = "text/event-stream", HasBody = true },
        new(HttpMethod.Post, "/v1/agent/runs/{id}/cancel"),
        new(HttpMethod.Get, "/v1/threads") { Query = ["cursor", "limit"] },
        new(HttpMethod.Get, "/v1/threads/{id}/messages") { Query = ["cursor", "limit"] },
        new(HttpMethod.Delete, "/v1/threads/{id}"),
        new(HttpMethod.Get, "/v1/results/{id}") { Query = ["page", "pageSize"] },
        new(HttpMethod.Get, "/v1/files/{id}") { Accept = "*/*" },
        new(HttpMethod.Post, "/v1/feedback") { HasBody = true },
        new(HttpMethod.Post, "/v1/confirmations/{id}") { HasBody = true }, // Approve / Reject of a card (E03 5.11.7, MVP)
        new(HttpMethod.Post, "/v1/voice/transcriptions") { HasBody = true, Multipart = true, MaxBodyBytes = AgentForwarder.MaxVoiceBodyBytes }, // E12 §5.1
    ];

    public static void MapRelay(this WebApplication app)
    {
        app.MapGet("/relay/config", GetConfig);
        // In Development a tenant may bring its own sign-in database in the tenants file (a remote tenant).
        if (app.Services.GetRequiredService<RelaySettings>() is { } relay && (relay.LoginConnectionString is not null || relay.Environment == RelaySettings.Development))
        {
            app.MapLogin();
        }

        if (app.Services.GetRequiredService<RelaySettings>().AgentControlDirectory is not null)
        {
            app.MapGet("/relay/agent", GetAgentAsync);
            app.MapPost("/relay/agent/restart", RestartAgentAsync);
        }

        foreach (var route in Routes)
        {
            app.MapMethods(
                "/relay" + route.Path,
                [route.Method.Method],
                (HttpContext context, AgentForwarder forwarder) => ForwardAsync(context, forwarder, route));
        }

        // No method restriction, so a known path with another method is 404 as well.
        app.MapFallback("{*path}", (HttpContext context) => RelayError.NotFound.WriteAsync(context));
    }

    private static async Task GetConfig(
        HttpContext context, TenantFile file, RelaySettings settings, RelayVersion version, AgentForwarder forwarder, UserDirectory directory)
    {
        RequestAudit.Of(context).Path = "/relay/config";
        var list = file.Read();
        if (list.Problem is not null)
        {
            await RelayError.ConfigInvalid(list.Problem).WriteAsync(context);
            return;
        }

        var model = await forwarder.ReadModelAsync(context.RequestAborted);
        context.Response.Headers.CacheControl = "no-store";
        await context.Response.WriteAsJsonAsync(
            new
            {
                environment = settings.Environment,
                version = version.Value,
                model, // null while the agent does not answer
                tenants = list.Tenants.Select(tenant => new
                {
                    key = tenant.Key,
                    displayName = tenant.DisplayName,

                    // null means "free entry", which only Development has (BR-API-E03-27).
                    allowedIdentities = tenant.AllowedIdentities ?? (settings.AllowsFreeIdentity ? null : []),

                    // Sign-in with the portal email and password of TBL_USER_MAS (LoginEndpoints).
                    canSignIn = directory.Serves(tenant),
                }),
                clientTypes = IdentityRules.ClientTypes,
            },
            context.RequestAborted);
    }

    private static async Task GetAgentAsync(HttpContext context, AgentControl control)
    {
        RequestAudit.Of(context).Path = "/relay/agent";
        var state = await control.ReadAsync(context.RequestAborted);
        context.Response.Headers.CacheControl = "no-store";
        await context.Response.WriteAsJsonAsync(new { available = state is not null, models = AgentControl.Models, state }, context.RequestAborted);
    }

    private static async Task RestartAgentAsync(HttpContext context, AgentControl control, ILogger<AgentControl> logger)
    {
        var audit = RequestAudit.Of(context);
        audit.Path = "/relay/agent/restart";

        // Another site cannot send this content type here without a permission that the relay never gives.
        if (!context.Request.HasJsonContentType() || await ReadModelAsync(context) is not { } model)
        {
            await RelayError.BadRequest.WriteAsync(context);
            return;
        }

        if (await control.ReadAsync(context.RequestAborted) is null)
        {
            await RelayError.NoAgentControl.WriteAsync(context);
            return;
        }

        var request = await control.RequestRestartAsync(model, context.RequestAborted);
        RelayLog.AgentRestart(logger, model, audit.RequestId);
        context.Response.StatusCode = StatusCodes.Status202Accepted;
        await context.Response.WriteAsJsonAsync(new { request }, context.RequestAborted);
    }

    /// <summary>One of <see cref="AgentControl.Models"/>, or null.</summary>
    private static async Task<string?> ReadModelAsync(HttpContext context)
    {
        try
        {
            using var body = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted);
            return body.RootElement.ValueKind == JsonValueKind.Object
                && body.RootElement.TryGetProperty("model", out var value) && value.ValueKind == JsonValueKind.String
                    ? AgentControl.Models.FirstOrDefault(model => model == value.GetString())
                    : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static Task ForwardAsync(HttpContext context, AgentForwarder forwarder, AgentRoute route)
    {
        var path = route.Path;
        if (path.Contains("{id}", StringComparison.Ordinal))
        {
            var id = context.GetRouteValue("id") as string ?? string.Empty;
            if (!IdPattern().IsMatch(id))
            {
                return RelayError.NotFound.WriteAsync(context);
            }

            path = path.Replace("{id}", id, StringComparison.Ordinal);
        }

        RequestAudit.Of(context).Path = "/relay" + path;
        return forwarder.ForwardAsync(context, route, path);
    }

    [GeneratedRegex(@"\A[A-Za-z0-9_-]{1,64}\z")]
    private static partial Regex IdPattern();
}
