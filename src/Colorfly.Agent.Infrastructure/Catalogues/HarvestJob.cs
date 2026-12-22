using Colorfly.Agent.Core.Admin;
using Colorfly.Agent.Core.Catalogues;
using Colorfly.Agent.Core.Tenancy;
using Hangfire;
using Hangfire.Common;
using Hangfire.States;

namespace Colorfly.Agent.Infrastructure.Catalogues;

/// <summary>
/// The job <c>HarvestJob.RunAsync</c> of the queue <c>admin</c> (E14 §3.13 step 1). A known failure, such as
/// <c>registry_not_found</c>, ends it Failed with that code, which <c>GET /admin/v1/jobs</c> shows.
/// </summary>
internal sealed class HarvestJob(IDynamicReportHarvester harvester, ITenantRegistry tenants)
{
    /// <summary>The Hangfire queue of the admin jobs.</summary>
    public const string Queue = "admin";

    [AutomaticRetry(Attempts = 0)]
    [Queue(Queue)]
    public async Task RunAsync(Guid tenantId, string actor, bool dryRun, CancellationToken ct)
    {
        if (!tenants.TryGetById(tenantId, out var entry) || entry.Status != TenantStatus.Enabled)
        {
            throw new AdminJobException("tenant_not_found", "the tenant is unknown here or not enabled");
        }

        try
        {
            await harvester.HarvestAsync(TenantContext.ForBackgroundWork(entry), dryRun, new(actor, ActorType.AdminApi), ct);
        }
        catch (TenantDbUnavailableException ex)
        {
            throw new AdminJobException("tenant_db_unavailable", ex.Reason);
        }
    }
}

/// <summary>Hangfire on the agent database, schema <c>hangfire</c>, queue <c>admin</c>.</summary>
internal sealed class HangfireHarvestJobs(Lazy<JobStorage> storage) : IHarvestJobs
{
    private readonly Lazy<BackgroundJobClient> client = new(() => new(storage.Value));

    public string Enqueue(TenantContext tenant, bool dryRun, Actor actor)
    {
        ArgumentNullException.ThrowIfNull(tenant);
        ArgumentNullException.ThrowIfNull(actor);
        try
        {
            var tenantId = tenant.TenantId;
            var name = actor.Name;
            return client.Value.Create(
                Job.FromExpression<HarvestJob>(job => job.RunAsync(tenantId, name, dryRun, CancellationToken.None), HarvestJob.Queue),
                new EnqueuedState(HarvestJob.Queue));
        }
        catch (BackgroundJobClientException ex)
        {
            throw new TenantAdminException(TenantAdminError.RegistryUnavailable, $"The job store cannot be used: {ex.GetType().Name}.");
        }
    }
}
