using System.Diagnostics;
using Microsoft.AspNetCore.Http.Features;

namespace Colorfly.TestClient.Relay;

/// <summary>What the log line of a request may show. Only values that passed validation are set.</summary>
internal sealed class RequestAudit
{
    public string RequestId { get; } = Guid.NewGuid().ToString();

    public string Path { get; set; } = "(not forwarded)";

    public string? TenantKey { get; set; }

    public string? UserCode { get; set; }

    public string? Role { get; set; }

    public string Outcome { get; set; } = "completed";

    public static RequestAudit Of(HttpContext context) => context.Features.GetRequiredFeature<RequestAudit>();
}

/// <summary>Gives each request an id and writes one line when it ends.</summary>
internal sealed class RequestLogMiddleware(RequestDelegate next, ILogger<RequestLogMiddleware> logger)
{
    public async Task InvokeAsync(HttpContext context)
    {
        var started = Stopwatch.GetTimestamp();
        var audit = new RequestAudit();
        context.Features.Set(audit);
        context.Response.Headers["X-Relay-Request-Id"] = audit.RequestId;

        try
        {
            await next(context);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            audit.Outcome = "client_closed";
        }
        catch (Exception failure)
        {
            // The type only: an exception text could repeat request data.
            RelayLog.RequestFailed(logger, failure.GetType().Name, audit.RequestId);
            audit.Outcome = "failed";
            if (context.Response.HasStarted)
            {
                context.Abort();
            }
            else
            {
                await RelayError.Internal.WriteAsync(context);
            }
        }
        finally
        {
            RelayLog.Request(
                logger,
                context.Request.Method,
                audit.Path,
                audit.TenantKey,
                audit.UserCode,
                audit.Role,
                context.Response.StatusCode,
                (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                audit.Outcome,
                audit.RequestId);
        }
    }
}
