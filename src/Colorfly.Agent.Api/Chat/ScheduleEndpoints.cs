using Colorfly.Agent.Core.Schedules;

namespace Colorfly.Agent.Api.Chat;

/// <summary>The endpoints of E11 §5.1: the caller's schedules, one with its last runs, and a stop at once (UC-SCH-02).</summary>
internal static class ScheduleEndpoints
{
    public const string ListSchedules = "listSchedules";
    public const string GetSchedule = "getSchedule";
    public const string StopSchedule = "stopSchedule";

    public static void MapSchedules(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/schedules", ListAsync)
            .WithName(ListSchedules)
            .WithTags("Schedules")
            .WithSummary("List the caller's scheduled reports")
            .WithDescription("Active, Paused and Failed schedules of the caller; with includeStopped=true also the Stopped ones. 429 has a Retry-After header.")
            .Produces<ScheduleList>(StatusCodes.Status200OK)
            .ProducesErrors(401, 403, 429, 500);
        endpoints.MapGet("/schedules/{scheduleId:guid}", GetAsync)
            .WithName(GetSchedule)
            .WithTags("Schedules")
            .WithSummary("One scheduled report with its last 10 runs")
            .WithDescription("404 is the same for an unknown schedule and one of somebody else. 429 has a Retry-After header.")
            .Produces<ScheduleDetail>(StatusCodes.Status200OK)
            .ProducesErrors(401, 403, 404, 429, 500);
        endpoints.MapDelete("/schedules/{scheduleId:guid}", StopAsync)
            .WithName(StopSchedule)
            .WithTags("Schedules")
            .WithSummary("Stop a scheduled report at once")
            .WithDescription("No card: the call itself is the decision. A stopped schedule never runs again; stopping it again gives 204 too. 404 is the same for an unknown schedule and one of somebody else.")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesErrors(401, 403, 404, 429, 500);
    }

    private static async Task ListAsync(HttpContext http, bool? includeStopped, RateLimits limits, IScheduler scheduler, SecurityEvents events, ChatTelemetry telemetry)
    {
        var caller = http.GetCaller();
        if (limits.TryCall(caller) is { } hit)
        {
            await RunEndpoints.RefuseAsync(http, caller, hit, events, telemetry);
            return;
        }

        var schedules = await scheduler.ListAsync(caller, includeStopped ?? false, http.RequestAborted);
        http.Response.Headers.CacheControl = "no-store";
        await http.Response.WriteAsJsonAsync(new ScheduleList(schedules), http.RequestAborted);
    }

    private static async Task GetAsync(HttpContext http, Guid scheduleId, RateLimits limits, IScheduler scheduler, SecurityEvents events, ChatTelemetry telemetry)
    {
        var caller = http.GetCaller();
        if (limits.TryCall(caller) is { } hit)
        {
            await RunEndpoints.RefuseAsync(http, caller, hit, events, telemetry);
            return;
        }

        if (await scheduler.GetAsync(caller, scheduleId, http.RequestAborted) is not { } schedule)
        {
            await ApiError.NotFound.WriteAsync(http);
            return;
        }

        http.Response.Headers.CacheControl = "no-store";
        await http.Response.WriteAsJsonAsync(schedule, http.RequestAborted);
    }

    private static async Task StopAsync(HttpContext http, Guid scheduleId, RateLimits limits, IScheduler scheduler, SecurityEvents events, ChatTelemetry telemetry)
    {
        var caller = http.GetCaller();
        if (limits.TryCall(caller) is { } hit)
        {
            await RunEndpoints.RefuseAsync(http, caller, hit, events, telemetry);
            return;
        }

        if (!await scheduler.StopAsync(caller, scheduleId, http.RequestAborted))
        {
            await ApiError.NotFound.WriteAsync(http);
            return;
        }

        http.Response.StatusCode = StatusCodes.Status204NoContent;
    }

    /// <param name="Schedules">The schedules, oldest first.</param>
    internal sealed record ScheduleList(IReadOnlyList<ScheduleView> Schedules);
}
