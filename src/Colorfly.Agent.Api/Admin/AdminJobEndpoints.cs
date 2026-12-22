using Colorfly.Agent.Core.Admin;

namespace Colorfly.Agent.Api.Admin;

/// <summary>
/// <c>GET /admin/v1/jobs</c>: the state of the background jobs in place of the Hangfire dashboard, which is mapped in no
/// environment (BR-ADM-E14-01, CON-027). <c>colorfly-admin jobs list</c> shows the same rows.
/// </summary>
internal static class AdminJobEndpoints
{
    public static void MapAdminJobs(this RouteGroupBuilder admin) =>
        admin.MapGet("/jobs", ListAsync)
            .AdminAction("job", "list", "List background jobs, newest first, paged; filters queue and status")
            .Produces<AdminPage<JobInfo>>()
            .AdminErrors(400);

    private static async Task<IResult> ListAsync(HttpContext http, IJobMonitor jobs, string? queue, string? status, string? page, string? pageSize)
    {
        if (AdminResults.Paging(page, pageSize, out var number, out var size) is { } error)
        {
            return AdminResults.Error(error);
        }

        queue = string.IsNullOrEmpty(queue) ? null : queue;
        status = string.IsNullOrEmpty(status) ? null : status;
        if (JobFilters.Problem(queue, status) is { } problem)
        {
            return AdminResults.Error(AdminResults.Invalid(problem.Field, problem.Issue));
        }

        return AdminResults.Ok(await jobs.ListAsync(queue, status, number, size, http.RequestAborted));
    }
}
