using System.Text.Json.Nodes;
using Colorfly.Agent.Core.Admin;
using Colorfly.Agent.Core.Catalogues;
using Colorfly.Agent.Core.Tenancy;

namespace Colorfly.Agent.Api.Admin;

/// <summary>
/// The dynamic-report drafts of a tenant (E14 §3.13, §5.2; E06 §3.8, FR-CAT-013): harvest, list, show, edit, publish and
/// reject. They call the same <see cref="ICatalogueDraftAdmin"/> as <c>colorfly-admin catalogue drafts ...</c>; the harvest
/// runs as a job of the queue <c>admin</c>, which <c>colorfly-admin catalogue harvest</c> runs at once.
/// </summary>
internal static class AdminDraftEndpoints
{
    private const string Area = "catalogue";
    private const string Drafts = "/tenants/{identifier}/catalogue/drafts";

    public static void MapAdminDrafts(this RouteGroupBuilder admin)
    {
        admin.MapPost(Drafts + ":harvest", HarvestAsync)
            .AdminAction(Area, "harvest", "Start the harvest of the dynamic-report registry of the tenant into drafts, as a job of the queue admin")
            .Accepts<HarvestInput>("application/json")
            .Produces<HarvestStarted>(StatusCodes.Status202Accepted)
            .AdminErrors(400, 404, 409, 503);
        admin.MapGet(Drafts, ListAsync)
            .AdminAction(Area, "list_drafts", "List the drafts of the tenant by table, the newest revision first, paged; filter status")
            .Produces<AdminPage<CatalogueDraft>>()
            .AdminErrors(400, 404, 409, 503);
        admin.MapGet(Drafts + "/{draftId}", GetAsync)
            .AdminAction(Area, "get_draft", "Show one draft with its proposed entry; every guess is marked suggested")
            .Produces<CatalogueDraft>()
            .AdminErrors(404, 409, 503);
        admin.MapPatch(Drafts + "/{draftId}", EditAsync)
            .AdminAction(Area, "edit_draft", "Change the reviewable fields of a draft; every field given counts as confirmed")
            .Accepts<DraftEditInput>("application/json")
            .Produces<CatalogueDraft>()
            .AdminErrors(400, 404, 409, 503);
        admin.MapPost(Drafts + "/{draftId}/publish", PublishAsync)
            .AdminAction(Area, "publish_draft", "Check a draft (BR-ADM-E14-25) and export it as YAML for a catalogue PR; the catalogue in use does not change")
            .Accepts<PublishDraftInput>("application/json")
            .Produces<DraftPublication>()
            .AdminErrors(400, 404, 409, 503);
        admin.MapPost(Drafts + "/{draftId}/reject", RejectAsync)
            .AdminAction(Area, "reject_draft", "Reject a draft with a reason; a later harvest skips its registry row until the row changes")
            .Accepts<RejectDraftInput>("application/json")
            .Produces<CatalogueDraft>()
            .AdminErrors(400, 404, 409, 503);
    }

    private static async Task<IResult> HarvestAsync(HttpContext http, IHarvestJobs jobs, ITenantRegistry tenants, string identifier)
    {
        var audit = http.GetAdminAudit();
        audit.Target["identifier"] = identifier;
        var (input, error) = await AdminResults.ReadAsync<HarvestInput>(http.Request, optional: true);
        if (error is not null)
        {
            return AdminResults.Error(error);
        }

        var tenant = AdminCatalogueEndpoints.TenantOf(tenants, identifier);
        var jobId = jobs.Enqueue(tenant, input?.DryRun ?? false, http.GetAdminCaller().Actor);
        audit.Target["jobId"] = jobId;
        http.Response.Headers.Location = $"{AdminPipeline.Prefix}/jobs?queue=admin";
        return AdminResults.Ok(new HarvestStarted(jobId), StatusCodes.Status202Accepted);
    }

    private static async Task<IResult> ListAsync(
        HttpContext http, ICatalogueDraftAdmin drafts, ITenantRegistry tenants, string identifier, string? status, string? page, string? pageSize)
    {
        http.GetAdminAudit().Target["identifier"] = identifier;
        if (AdminResults.Paging(page, pageSize, out var number, out var size) is { } error)
        {
            return AdminResults.Error(error);
        }

        var tenant = AdminCatalogueEndpoints.TenantOf(tenants, identifier);
        return AdminResults.Ok(await drafts.ListAsync(tenant, string.IsNullOrEmpty(status) ? null : status, number, size, http.RequestAborted));
    }

    private static async Task<IResult> GetAsync(HttpContext http, ICatalogueDraftAdmin drafts, ITenantRegistry tenants, string identifier, string draftId)
    {
        var tenant = Target(http, tenants, identifier, draftId, out var id);
        return AdminResults.Ok(await drafts.GetAsync(tenant, id, http.RequestAborted));
    }

    private static async Task<IResult> EditAsync(HttpContext http, ICatalogueDraftAdmin drafts, ITenantRegistry tenants, string identifier, string draftId)
    {
        var tenant = Target(http, tenants, identifier, draftId, out var id);
        var (body, error) = await AdminResults.ReadAsync<JsonObject>(http.Request);
        if (error is not null)
        {
            return AdminResults.Error(error);
        }

        var edit = DraftEdit.Parse(body);
        http.GetAdminAudit().ChangedFields = edit.ChangedFields;
        return AdminResults.Ok(await drafts.EditAsync(tenant, id, edit, http.GetAdminCaller().Actor, http.RequestAborted));
    }

    private static async Task<IResult> PublishAsync(HttpContext http, ICatalogueDraftAdmin drafts, ITenantRegistry tenants, string identifier, string draftId)
    {
        var tenant = Target(http, tenants, identifier, draftId, out var id);
        var (input, error) = await AdminResults.ReadAsync<PublishDraftInput>(http.Request, optional: true);
        if (error is not null)
        {
            return AdminResults.Error(error);
        }

        return AdminResults.Ok(await drafts.PublishAsync(tenant, id, input?.Reviewer, folder: null, http.GetAdminCaller().Actor, http.RequestAborted));
    }

    private static async Task<IResult> RejectAsync(HttpContext http, ICatalogueDraftAdmin drafts, ITenantRegistry tenants, string identifier, string draftId)
    {
        var tenant = Target(http, tenants, identifier, draftId, out var id);
        var (input, error) = await AdminResults.ReadAsync<RejectDraftInput>(http.Request, optional: true);
        if (error is not null)
        {
            return AdminResults.Error(error);
        }

        return AdminResults.Ok(await drafts.RejectAsync(tenant, id, input?.Reason, http.GetAdminCaller().Actor, http.RequestAborted));
    }

    /// <summary>The tenant, and the draft id; an id that is no GUID is a draft that does not exist.</summary>
    private static TenantContext Target(HttpContext http, ITenantRegistry tenants, string identifier, string draftId, out Guid id)
    {
        var audit = http.GetAdminAudit();
        audit.Target["identifier"] = identifier;
        audit.Target["draftId"] = draftId;
        var tenant = AdminCatalogueEndpoints.TenantOf(tenants, identifier);
        return Guid.TryParseExact(draftId, "D", out id)
            ? tenant
            : throw new TenantAdminException(TenantAdminError.NotFound, "The tenant has no draft with this id.");
    }
}

/// <summary>The body of <c>POST …/catalogue/drafts:harvest</c>; it may be left out.</summary>
/// <param name="DryRun">Count only; the job writes nothing.</param>
internal sealed record HarvestInput(bool? DryRun);

/// <summary>The answer of <c>POST …/catalogue/drafts:harvest</c>: the job, as <c>GET /admin/v1/jobs?queue=admin</c> shows it.</summary>
internal sealed record HarvestStarted(string JobId);

/// <summary>The body of <c>PATCH …/catalogue/drafts/{draftId}</c> (E14 §3.13 step 4): only the fields given change.</summary>
/// <param name="Title">en and hi.</param>
/// <param name="Synonyms">en, hi and hinglish.</param>
/// <param name="AllowedRoles">Portal roles.</param>
/// <param name="ScopeColumn">column (an output column), keyType and mode.</param>
/// <param name="FreshnessDataset">Dataset keys of <c>ai.data_freshness</c>.</param>
/// <param name="UnitScale">INR, INR_LAKH, INR_CR, units, percent or none.</param>
/// <param name="Columns">By output column: <c>{unit, pii}</c>.</param>
internal sealed record DraftEditInput(
    DraftTitle? Title,
    OverrideSynonyms? Synonyms,
    IReadOnlyList<string>? AllowedRoles,
    DraftScope? ScopeColumn,
    IReadOnlyList<string>? FreshnessDataset,
    string? UnitScale,
    IReadOnlyDictionary<string, DraftColumnInput>? Columns);

/// <param name="Unit">The confirmed unit; null for none.</param>
/// <param name="Pii">none, name, phone, email, address, govt_id or other.</param>
internal sealed record DraftColumnInput(string? Unit, string? Pii);

/// <summary>The body of <c>POST …/drafts/{draftId}/publish</c>.</summary>
/// <param name="Reviewer">Name of the reviewer; required.</param>
internal sealed record PublishDraftInput(string? Reviewer);

/// <summary>The body of <c>POST …/drafts/{draftId}/reject</c>.</summary>
/// <param name="Reason">Why, at most 500 characters; required.</param>
internal sealed record RejectDraftInput(string? Reason);
