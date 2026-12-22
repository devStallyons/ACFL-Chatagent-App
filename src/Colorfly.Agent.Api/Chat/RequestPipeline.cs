using System.Text.RegularExpressions;
using Colorfly.Agent.Core.Audit;

namespace Colorfly.Agent.Api.Chat;

/// <summary>
/// Around every <c>/v1</c> request: the common response headers, the IP block, and an answer in the one error format
/// also for unknown paths and unexpected exceptions.
/// </summary>
internal sealed partial class RequestPipeline(
    ClientAddress addresses,
    LoginGuard guard,
    IAuditLog audit,
    ChatTelemetry telemetry,
    TimeProvider time,
    ILogger<RequestPipeline> logger) : IMiddleware
{
    public const string RequestIdHeader = "X-Request-Id";

    private static readonly TimeSpan AuditTime = TimeSpan.FromSeconds(2);
    public static readonly string ApiVersion = ReadApiVersion();

    public async Task InvokeAsync(HttpContext context, RequestDelegate next)
    {
        var requestId = context.Request.Headers[RequestIdHeader] is [{ } sent] && RequestIdPattern().IsMatch(sent) ? sent : Guid.NewGuid().ToString();
        context.Response.Headers["X-Colorfly-Api-Version"] = ApiVersion;
        context.Response.Headers[RequestIdHeader] = requestId;
        using var scope = logger.BeginScope(new Dictionary<string, object> { ["ClientRequestId"] = requestId });
        try
        {
            if (guard.BlockedFor(addresses.Of(context)) is { } wait)
            {
                telemetry.CountRateLimited("ip_block");
                await ApiError.RateLimited(wait).WriteAsync(context);
                return;
            }

            await next(context);

            // 405 would tell a caller without a login which paths exist.
            if (context.Response is { HasStarted: false, ContentType: null, StatusCode: StatusCodes.Status404NotFound or StatusCodes.Status405MethodNotAllowed })
            {
                context.Response.Headers.Remove("Allow");
                await ApiError.NotFound.WriteAsync(context);
            }
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            // Nobody is there to read an answer.
        }
        catch (Exception ex)
        {
            LogUnexpected(ex.GetType().FullName, ex.StackTrace);
            if (!context.Response.HasStarted)
            {
                await ApiError.Internal(await TryAuditAsync(requestId, ex)).WriteAsync(context);
            }
        }
        finally
        {
            telemetry.CountRequest((context.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText ?? "unmatched", context.Response.StatusCode);
        }
    }

    private static string ReadApiVersion()
    {
        using var file = typeof(RequestPipeline).Assembly.GetManifestResourceStream("contracts.VERSION")
            ?? throw new InvalidOperationException("The contract version is not embedded.");
        using var reader = new StreamReader(file);
        return reader.ReadToEnd().Trim();
    }

    private async Task<string?> TryAuditAsync(string requestId, Exception cause)
    {
        try
        {
            using var limit = new CancellationTokenSource(AuditTime, time);
            return await audit.WriteEventAsync(
                new AuditEvent("request_failed", "system", AuditOutcome.Failed)
                {
                    Payload = new Dictionary<string, object?> { ["requestId"] = requestId, ["error"] = cause.GetType().Name },
                },
                limit.Token);
        }
        catch (Exception ex)
        {
            LogAuditFailed(ex.GetType().Name);
            return null;
        }
    }

    [GeneratedRegex(@"^[A-Za-z0-9._-]{1,64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex RequestIdPattern();

    // Without the message of the exception, which can quote the question or a connection string.
    [LoggerMessage(EventId = 3020, EventName = "api.request_failed", Level = LogLevel.Error, Message = "A request failed with {type}\n{stack}")]
    private partial void LogUnexpected(string? type, string? stack);

    [LoggerMessage(EventId = 3021, EventName = "api.audit_unavailable", Level = LogLevel.Error, Message = "The failed request has no audit event: {error}")]
    private partial void LogAuditFailed(string error);
}
