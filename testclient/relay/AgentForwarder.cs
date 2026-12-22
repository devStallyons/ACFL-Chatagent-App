using System.Buffers;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Primitives;

namespace Colorfly.TestClient.Relay;

/// <summary>
/// Sends an allow-listed request to the agent with the credentials of the chosen tenant and streams the answer back
/// (BR-API-E03-24, BR-API-E03-25). The request is built from scratch: no header of the browser is copied, so
/// Authorization, Cookie and X-Colorfly-* cannot pass.
/// </summary>
internal sealed class AgentForwarder(RelaySettings settings, RelayVersion version, TenantFile tenants, SessionCookie sessions) : IDisposable
{
    /// <summary>Above the agent's own 64 KB limit, so that the agent reports a body that is too large.</summary>
    public const int MaxBodyBytes = 1024 * 1024;

    /// <summary>A voice clip of the agent's 2 MB and room for the multipart framing (E12 §5.1); only that route.</summary>
    public const int MaxVoiceBodyBytes = 2_097_152 + 65_536;

    private const int CopyBufferBytes = 16 * 1024;

    private static readonly string[] PassedResponseHeaders =
    [
        "Content-Type",
        "Content-Length",
        "Content-Disposition",
        "Cache-Control",
        "Retry-After",
        "X-Accel-Buffering",
        "X-Colorfly-Api-Version",
        "X-Colorfly-Run-Id",
        "X-Request-Id",
    ];

    // Not IHttpClientFactory: its handlers can log request headers.
    private readonly HttpMessageInvoker _agent = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.None,
        ConnectTimeout = TimeSpan.FromSeconds(5),
        PooledConnectionLifetime = TimeSpan.FromMinutes(1),
        UseCookies = false,
        UseProxy = false,
    });

    public void Dispose() => _agent.Dispose();

    /// <summary>The model that answers, from <c>GET /version</c> of the agent; null when the agent cannot be reached.</summary>
    public async Task<string?> ReadModelAsync(CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(settings.AgentBaseUrl, "/version"));
            using var response = await _agent.SendAsync(request, limit.Token);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            using var body = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(limit.Token), cancellationToken: limit.Token);
            return body.RootElement.TryGetProperty("model", out var model) && model.ValueKind == JsonValueKind.String ? model.GetString() : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException
            || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return null;
        }
    }

    public async Task ForwardAsync(HttpContext context, AgentRoute route, string path)
    {
        var (caller, rejection) = ReadCaller(context);
        if (caller is null)
        {
            await rejection!.WriteAsync(context);
            return;
        }

        using var request = new HttpRequestMessage(route.Method, new Uri(settings.AgentBaseUrl, path + QueryOf(context, route)));
        if (route.HasBody)
        {
            var contentType = new MediaTypeHeaderValue("application/json", "utf-8");
            if (route.Multipart && !TryMultipart(context, out contentType))
            {
                await RelayError.BadRequest.WriteAsync(context);
                return;
            }

            if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size)
            {
                size.MaxRequestBodySize = route.MaxBodyBytes;
            }

            var (body, problem) = await ReadBodyAsync(context);
            if (body is null)
            {
                await problem!.WriteAsync(context);
                return;
            }

            request.Content = new ByteArrayContent(body);
            request.Content.Headers.ContentType = contentType;
        }

        request.Headers.Add("Authorization", "Bearer " + caller.Tenant.Secret);
        request.Headers.Add("X-Colorfly-Tenant", caller.Tenant.Identifier);
        request.Headers.Add("X-Colorfly-User", caller.UserCode);
        request.Headers.Add("X-Colorfly-Role", caller.Role);
        request.Headers.Add("X-Colorfly-Client", $"{caller.ClientType}/testclient-{version.Value}");
        request.Headers.Add("X-Request-Id", RequestAudit.Of(context).RequestId);
        request.Headers.Add("Accept", route.Accept);

        await SendAsync(context, request);
    }

    private async Task SendAsync(HttpContext context, HttpRequestMessage request)
    {
        var audit = RequestAudit.Of(context);
        using var timeout = new CancellationTokenSource(settings.RunTimeout);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, timeout.Token);
        try
        {
            using var response = await _agent.SendAsync(request, stop.Token);
            await CopyAsync(response, context.Response, stop.Token);
        }
        catch (Exception failure) when (failure is HttpRequestException or IOException or OperationCanceledException)
        {
            if (context.RequestAborted.IsCancellationRequested)
            {
                // Leaving closes the connection to the agent, which then cancels the run.
                audit.Outcome = "client_closed";
                return;
            }

            audit.Outcome = timeout.IsCancellationRequested ? "agent_timeout" : "agent_unavailable";
            if (context.Response.HasStarted)
            {
                // Cut the connection: a clean end would look like a complete answer.
                context.Abort();
                return;
            }

            await (timeout.IsCancellationRequested ? RelayError.UpstreamTimeout : RelayError.UpstreamUnavailable).WriteAsync(context);
        }
    }

    /// <summary>Writes and flushes every chunk as it arrives, so no event waits for the next one.</summary>
    private static async Task CopyAsync(HttpResponseMessage source, HttpResponse target, CancellationToken cancellationToken)
    {
        await using var body = await source.Content.ReadAsStreamAsync(cancellationToken);

        target.StatusCode = (int)source.StatusCode;
        foreach (var name in PassedResponseHeaders)
        {
            if (source.Headers.NonValidated.TryGetValues(name, out var values)
                || source.Content.Headers.NonValidated.TryGetValues(name, out values))
            {
                target.Headers[name] = new StringValues([.. values]);
            }
        }

        await target.StartAsync(cancellationToken);
        await target.Body.FlushAsync(cancellationToken);

        var buffer = ArrayPool<byte>.Shared.Rent(CopyBufferBytes);
        try
        {
            int read;
            while ((read = await body.ReadAsync(buffer, cancellationToken)) > 0)
            {
                await target.Body.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                await target.Body.FlushAsync(cancellationToken);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    private (Caller? Caller, RelayError? Rejection) ReadCaller(HttpContext context)
    {
        var list = tenants.Read();
        if (list.Problem is not null)
        {
            return (null, RelayError.ConfigInvalid(list.Problem));
        }

        // A signed-in browser chats as its user: the cookie wins over any X-Relay-* header (LoginEndpoints).
        var session = sessions.Read(context);
        var key = session?.TenantKey ?? SingleHeader(context, "X-Relay-Tenant");
        if (list.Tenants.FirstOrDefault(candidate => candidate.Key == key) is not { } tenant)
        {
            return (null, list.Tenants.Count == 0 ? RelayError.NoTenants : RelayError.UnknownTenant);
        }

        var audit = RequestAudit.Of(context);
        audit.TenantKey = tenant.Key;

        var user = session?.UserCode ?? SingleHeader(context, "X-Relay-User");
        var role = session?.Role ?? SingleHeader(context, "X-Relay-Role");
        var clientType = SingleHeader(context, "X-Relay-Client") ?? (session is null ? null : "web");
        if (!IdentityRules.IsUserCode(user) || !IdentityRules.IsRole(role) || !IdentityRules.IsClientType(clientType))
        {
            return (null, RelayError.BadIdentity);
        }

        audit.UserCode = user;
        audit.Role = role;
        var allowed = settings.AllowsFreeIdentity
            || tenant.AllowedIdentities?.Any(identity => identity.UserCode == user && identity.Role == role) == true;
        return allowed ? (new Caller(tenant, user!, role!, clientType!), null) : (null, RelayError.IdentityNotAllowed);
    }

    private static string? SingleHeader(HttpContext context, string name) =>
        context.Request.Headers[name] is { Count: 1 } values ? values[0] : null;

    private static string QueryOf(HttpContext context, AgentRoute route)
    {
        var query = QueryString.Empty;
        foreach (var name in route.Query)
        {
            if (context.Request.Query[name] is { Count: 1 } values)
            {
                query = query.Add(name, values[0] ?? string.Empty);
            }
        }

        return query.ToUriComponent();
    }

    /// <summary>multipart/form-data with a boundary, which the agent needs to read the parts; nothing else.</summary>
    private static bool TryMultipart(HttpContext context, out MediaTypeHeaderValue contentType)
    {
        contentType = null!;
        if (!MediaTypeHeaderValue.TryParse(context.Request.ContentType, out var parsed)
            || !string.Equals(parsed.MediaType, "multipart/form-data", StringComparison.OrdinalIgnoreCase)
            || !parsed.Parameters.Any(parameter => string.Equals(parameter.Name, "boundary", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(parameter.Value)))
        {
            return false;
        }

        contentType = parsed;
        return true;
    }

    private static async Task<(byte[]? Body, RelayError? Problem)> ReadBodyAsync(HttpContext context)
    {
        try
        {
            using var body = new MemoryStream();
            await context.Request.Body.CopyToAsync(body, context.RequestAborted);
            return (body.ToArray(), null);
        }
        catch (BadHttpRequestException refused)
        {
            return (null, refused.StatusCode == StatusCodes.Status413PayloadTooLarge ? RelayError.PayloadTooLarge : RelayError.BadRequest);
        }
    }

    private sealed class Caller(RelayTenant tenant, string userCode, string role, string clientType)
    {
        public RelayTenant Tenant { get; } = tenant;

        public string UserCode { get; } = userCode;

        public string Role { get; } = role;

        public string ClientType { get; } = clientType;
    }
}
