using Colorfly.Agent.Api.Telemetry;
using Colorfly.Agent.Core.Hosting;
using Colorfly.Agent.Core.Runs;
using Microsoft.AspNetCore.Mvc;

namespace Colorfly.Agent.Api.Chat;

/// <summary><c>POST /v1/agent/runs</c> and <c>POST /v1/agent/runs/{runId}/cancel</c> (E03 §5.2, §5.6).</summary>
internal static class RunEndpoints
{
    public const string StartRun = "startRun";
    public const string CancelRun = "cancelRun";

    public static void MapRuns(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost("/agent/runs", StartAsync)
            .WithMetadata(new RequestSizeLimitAttribute(ChatApiOptions.MaxBodyBytes))
            .WithName(StartRun)
            .WithTags("Runs")
            .WithSummary("Ask a question and receive the answer as AG-UI events")
            .WithDescription("The stream ends with exactly one RUN_FINISHED or RUN_ERROR. The colorfly.* events are described in contracts/events. 429 and 503 have a Retry-After header.")
            .Produces<string>(StatusCodes.Status200OK, "text/event-stream")
            .ProducesErrors(400, 401, 403, 404, 409, 429, 500, 503);
        endpoints.MapPost("/agent/runs/{runId}/cancel", CancelAsync)
            .WithName(CancelRun)
            .WithTags("Runs")
            .WithSummary("Stop a running answer")
            .WithDescription("202 when the run is being stopped, 200 with its final state when it had already ended. 429 has a Retry-After header.")
            .Produces<CancelBody>(StatusCodes.Status200OK)
            .Produces<CancelBody>(StatusCodes.Status202Accepted)
            .ProducesErrors(400, 401, 403, 404, 429, 500);
    }

    internal static void ProducesErrors(this RouteHandlerBuilder endpoint, params ReadOnlySpan<int> statuses)
    {
        foreach (var status in statuses)
        {
            endpoint.Produces<ErrorBody>(status);
        }
    }

    private static async Task StartAsync(
        HttpContext http,
        IShutdownCoordinator shutdown,
        RateLimits limits,
        IRunStore store,
        SecurityEvents events,
        ChatTelemetry telemetry,
        RunExecutor executor,
        InstanceName instance,
        TimeProvider time)
    {
        if (shutdown.IsStopping)
        {
            await ApiError.ServiceStopping.WriteAsync(http);
            return;
        }

        var caller = http.GetCaller();
        var (slot, hit) = limits.TryStartRun(caller);
        if (slot is null)
        {
            await RefuseAsync(http, caller, hit!, events, telemetry);
            return;
        }

        using (slot)
        {
            var (request, issues) = await RunRequestReader.ReadAsync(http);
            if (request is null)
            {
                await ApiError.Invalid(issues).WriteAsync(http);
                return;
            }

            // Not cancelled by a disconnect: afterwards it must be certain whether the run exists.
            var context = new RunContext(request.RunId, request.ThreadId, caller, time.GetUtcNow());
            var result = await store.StartAsync(new(context, request.Turn, request.MessageId, instance.Value), CancellationToken.None);
            switch (result)
            {
                case RunStartResult.Started:
                    if (request.TenantHints.Count > 0)
                    {
                        events.TenantHintsIgnored(caller, request.RunId, request.TenantHints);
                    }

                    await executor.ExecuteAsync(http, context, request.Turn, slot);
                    return;
                case RunStartResult.ThreadNotFound:
                    events.ForeignReference(caller, "thread", request.ThreadId);
                    await ApiError.NotFound.WriteAsync(http);
                    return;
                case RunStartResult.ThreadDeleted: // never shown or continued again; not a foreign id either
                    await ApiError.NotFound.WriteAsync(http);
                    return;
                case RunStartResult.RunIdNotFound:
                    events.ForeignReference(caller, "run", request.RunId.Value);
                    await ApiError.NotFound.WriteAsync(http);
                    return;
                case RunStartResult.RunIdUsed:
                    await ApiError.Invalid([new FieldIssue("runId", "runId already used")]).WriteAsync(http);
                    return;
                case RunStartResult.ThreadBusy:
                    await ApiError.ThreadBusy.WriteAsync(http);
                    return;
                default:
                    throw new InvalidOperationException($"Unknown result {result}.");
            }
        }
    }

    private static async Task CancelAsync(
        string runId, HttpContext http, RateLimits limits, IRunStore store, RunRegistry runs, SecurityEvents events, ChatTelemetry telemetry)
    {
        var caller = http.GetCaller();
        if (limits.TryCall(caller) is { } hit)
        {
            await RefuseAsync(http, caller, hit, events, telemetry);
            return;
        }

        if (!ClientId.IsValid(runId))
        {
            await ApiError.NotFound.WriteAsync(http);
            return;
        }

        var id = new RunId(runId);
        var result = await store.RequestCancelAsync(caller, id, http.RequestAborted);
        if (result is not (CancelRequestResult.Foreign or CancelRequestResult.NotFound)
            && http.RequestServices.GetService<Core.Exports.IExportCancels>() is { } exports)
        {
            // The files the run left to the job RenderExport stop as well (UC-EXP-02 5b), also after the run has ended.
            await exports.CancelRunAsync(caller, id, http.RequestAborted);
        }

        switch (result)
        {
            case CancelRequestResult.Requested:
                runs.Cancel(id, CancelReason.Requested); // when another instance works on it, that one finds the note
                http.Response.StatusCode = StatusCodes.Status202Accepted;
                await http.Response.WriteAsJsonAsync(new CancelBody(runId, "Cancelling"), http.RequestAborted);
                return;
            case CancelRequestResult.Foreign:
                events.ForeignReference(caller, "run", runId);
                await ApiError.NotFound.WriteAsync(http);
                return;
            case CancelRequestResult.NotFound:
                await ApiError.NotFound.WriteAsync(http);
                return;
            case CancelRequestResult.Finished or CancelRequestResult.Error or CancelRequestResult.Cancelled:
                await http.Response.WriteAsJsonAsync(new CancelBody(runId, result.ToString()), http.RequestAborted);
                return;
            default:
                throw new InvalidOperationException($"Unknown result {result}.");
        }
    }

    internal static Task RefuseAsync(HttpContext http, TenantUserContext caller, LimitHit hit, SecurityEvents events, ChatTelemetry telemetry)
    {
        telemetry.CountRateLimited(hit.Name);
        events.RateLimited(caller, hit.Name);
        return ApiError.RateLimited(hit.RetryAfter).WriteAsync(http);
    }
}

/// <param name="RunId">The run.</param>
/// <param name="Status"><c>Cancelling</c>, or the final state when the run had already ended.</param>
internal sealed record CancelBody(string RunId, string Status);

/// <summary>Name of this process in the table of the runs, which has room for 64 characters.</summary>
internal sealed class InstanceName(InstanceId id)
{
    public string Value { get; } = id.Value.Length <= 64 ? id.Value : id.Value[^64..];
}
