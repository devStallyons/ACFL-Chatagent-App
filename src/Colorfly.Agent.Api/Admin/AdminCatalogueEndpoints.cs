using System.Text.Json.Nodes;
using Colorfly.Agent.Api.Chat;
using Colorfly.Agent.Core.Admin;
using Colorfly.Agent.Core.Catalogues;
using Colorfly.Agent.Core.Tenancy;
using Microsoft.AspNetCore.Mvc;

namespace Colorfly.Agent.Api.Admin;

/// <summary>
/// The catalogue routes of the admin API (E14 §3.3, §5.2; E06 §3.4, §3.5). They call the same <see cref="ICatalogueAdmin"/>
/// and <see cref="ICatalogueOverrideAdmin"/> as <c>colorfly-admin catalogue ...</c>, so both give the same rows and events.
/// </summary>
internal static class AdminCatalogueEndpoints
{
    private const string Area = "catalogue";

    /// <summary>
    /// A bundle of 10 MB, the form around it and a little more: a bigger one is refused by the service as too large with 400
    /// (TC-ADM-009 (d)) rather than by the server with 413.
    /// </summary>
    private const long MaxRequestBytes = 12L * 1024 * 1024;

    public static void MapAdminCatalogue(this RouteGroupBuilder admin)
    {
        admin.MapPost("/catalogue/versions", PublishAsync)
            .AdminAction(Area, "publish", "Check a bundle (zip, at most 10 MB) and store it as a version; it becomes Active unless dryRun or a failed tenant check")
            .Accepts<PublishForm>("multipart/form-data")
            .Produces<CataloguePublishResult>(StatusCodes.Status201Created)
            .Produces<CataloguePublishResult>()
            .AdminErrors(400, 404, 409, 503)
            .Produces(StatusCodes.Status415UnsupportedMediaType) // not a multipart form: empty body
            .WithMetadata(new RequestSizeLimitAttribute(MaxRequestBytes))
            .DisableAntiforgery();
        admin.MapGet("/catalogue/versions", ListVersionsAsync)
            .AdminAction(Area, "list", "List the stored versions, newest first, paged")
            .Produces<AdminPage<CatalogueVersionInfo>>()
            .AdminErrors(400, 503);
        admin.MapGet("/catalogue/publications", ListPublicationsAsync)
            .AdminAction(Area, "list_publications", "List every publish attempt, also the rejected ones, newest first, paged")
            .Produces<AdminPage<CataloguePublication>>()
            .AdminErrors(400, 503);
        admin.MapGet("/catalogue", GetActiveAsync)
            .AdminAction(Area, "get", "Show the Active version, its entries and what this instance has loaded")
            .Produces<ActiveCatalogue>()
            .AdminErrors(503);
        admin.MapPost("/catalogue/versions/{version}/activate", ActivateAsync)
            .AdminAction(Area, "activate", "Make a stored version the Active one, for example to roll back")
            .Produces<CatalogueVersionInfo>()
            .AdminErrors(404, 503);
        admin.MapPost("/catalogue/validate", ValidateAsync)
            .AdminAction(Area, "validate", "Check a stored version, or the Active one, against the views of a tenant")
            .Accepts<ValidateInput>("application/json")
            .Produces<CatalogueValidation>()
            .AdminErrors(400, 404, 409, 503);
        admin.MapGet("/tenants/{identifier}/catalogue-overrides", ListOverridesAsync)
            .AdminAction(Area, "list_overrides", "List the catalogue overrides of a tenant")
            .Produces<IReadOnlyList<CatalogueOverride>>()
            .AdminErrors(404, 409, 503);
        admin.MapPut("/tenants/{identifier}/catalogue-overrides/{entryId}", SetOverrideAsync)
            .AdminAction(Area, "set_override", "Switch an entry off or on, or add synonyms, for one tenant; a field left out stays, null clears it")
            .Accepts<OverrideInput>("application/json")
            .Produces<CatalogueOverride>()
            .AdminErrors(400, 404, 409, 503);
        admin.MapDelete("/tenants/{identifier}/catalogue-overrides/{entryId}", DeleteOverrideAsync)
            .AdminAction(Area, "delete_override", "Delete the override of an entry for one tenant")
            .Produces(StatusCodes.Status204NoContent)
            .AdminErrors(404, 409, 503);
    }

    private static async Task<IResult> PublishAsync(HttpContext http, ICatalogueAdmin catalogue, ITenantRegistry tenants)
    {
        if (!http.Request.HasFormContentType)
        {
            return AdminResults.Error(AdminResults.Invalid("body", "must be multipart/form-data with the file bundle"));
        }

        IFormCollection form;
        try
        {
            form = await http.Request.ReadFormAsync(http.RequestAborted);
        }
        catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            return AdminResults.Error(AdminResults.Invalid("bundle", "too_large: a bundle has at most 10 MB"));
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or BadHttpRequestException)
        {
            return AdminResults.Error(AdminResults.Invalid("body", "is not a readable multipart form"));
        }

        if (form.Files.GetFile("bundle") is not { } bundle)
        {
            return AdminResults.Error(AdminResults.Invalid("bundle", "the zip file is required"));
        }

        var issues = new List<FieldIssue>();
        var dryRun = Flag(form, "dryRun", issues);
        var force = Flag(form, "force", issues);
        if (issues.Count > 0)
        {
            return AdminResults.Error(ApiError.Invalid(issues));
        }

        TenantContext? tenant = null;
        if (form["validateTenantId"] is [{ Length: > 0 } identifier])
        {
            http.GetAdminAudit().Target["validateTenantId"] = identifier;
            tenant = TenantOf(tenants, identifier);
        }

        try
        {
            await using var stream = bundle.OpenReadStream();
            var published = await catalogue.PublishAsync(stream, new(tenant, dryRun, force), http.GetAdminCaller().Actor, http.RequestAborted);
            http.GetAdminAudit().Target["version"] = published.Version;
            if (published.AlreadyStored)
            {
                return AdminResults.Ok(published);
            }

            http.Response.Headers.Location = $"{AdminPipeline.Prefix}/catalogue/versions?version={Uri.EscapeDataString(published.Version)}";
            return AdminResults.Ok(published, StatusCodes.Status201Created);
        }
        catch (TenantDbUnavailableException)
        {
            return TenantDbUnavailable();
        }
    }

    private static async Task<IResult> ListVersionsAsync(ICatalogueAdmin catalogue, string? page, string? pageSize, CancellationToken ct)
    {
        if (AdminResults.Paging(page, pageSize, out var number, out var size) is { } error)
        {
            return AdminResults.Error(error);
        }

        var versions = await catalogue.ListVersionsAsync(number, size, ct);
        return AdminResults.Ok(new AdminPage<CatalogueVersionInfo>(versions.Items, versions.Page, versions.PageSize, versions.Total));
    }

    private static async Task<IResult> ListPublicationsAsync(ICatalogueAdmin catalogue, string? page, string? pageSize, CancellationToken ct)
    {
        if (AdminResults.Paging(page, pageSize, out var number, out var size) is { } error)
        {
            return AdminResults.Error(error);
        }

        var attempts = await catalogue.ListPublicationsAsync(number, size, ct);
        return AdminResults.Ok(new AdminPage<CataloguePublication>(attempts.Items, attempts.Page, attempts.PageSize, attempts.Total));
    }

    private static async Task<IResult> GetActiveAsync(ICatalogueAdmin catalogue, CancellationToken ct) => AdminResults.Ok(await catalogue.GetActiveAsync(ct));

    private static async Task<IResult> ActivateAsync(HttpContext http, ICatalogueAdmin catalogue, string version)
    {
        http.GetAdminAudit().Target["version"] = version;
        return AdminResults.Ok(await catalogue.ActivateAsync(version, http.GetAdminCaller().Actor, http.RequestAborted));
    }

    private static async Task<IResult> ValidateAsync(HttpContext http, ICatalogueAdmin catalogue, ITenantRegistry tenants)
    {
        var (input, error) = await AdminResults.ReadAsync<ValidateInput>(http.Request);
        if (error is not null)
        {
            return AdminResults.Error(error);
        }

        if (string.IsNullOrEmpty(input!.TenantId))
        {
            return AdminResults.Error(AdminResults.Invalid("tenantId", "is required"));
        }

        var audit = http.GetAdminAudit();
        audit.Target["identifier"] = input.TenantId;
        audit.Target["version"] = input.Version;
        var tenant = TenantOf(tenants, input.TenantId);
        try
        {
            return AdminResults.Ok(await catalogue.ValidateAsync(tenant, string.IsNullOrEmpty(input.Version) ? null : input.Version, http.GetAdminCaller().Actor, http.RequestAborted));
        }
        catch (TenantDbUnavailableException)
        {
            return TenantDbUnavailable();
        }
    }

    private static async Task<IResult> ListOverridesAsync(HttpContext http, ICatalogueOverrideAdmin overrides, ITenantRegistry tenants, string identifier)
    {
        http.GetAdminAudit().Target["identifier"] = identifier;
        return AdminResults.Ok(await overrides.ListAsync(TenantOf(tenants, identifier), http.RequestAborted));
    }

    private static async Task<IResult> SetOverrideAsync(HttpContext http, ICatalogueOverrideAdmin overrides, ITenantRegistry tenants, string identifier, string entryId)
    {
        var audit = http.GetAdminAudit();
        audit.Target["identifier"] = identifier;
        audit.Target["entryId"] = entryId;
        var (body, error) = await AdminResults.ReadAsync<JsonObject>(http.Request);
        if (error is not null)
        {
            return AdminResults.Error(error);
        }

        var change = CatalogueOverrideChange.Parse(body);
        audit.ChangedFields = [.. new[] { (change.SetsEnabled, "enabled"), (change.SetsSynonyms, "synonyms"), (change.SetsValueSynonyms, "valueSynonyms") }
            .Where(field => field.Item1).Select(field => field.Item2)];
        var tenant = TenantOf(tenants, identifier);
        return AdminResults.Ok(await overrides.SetAsync(tenant, entryId, change, http.GetAdminCaller().Actor, http.RequestAborted));
    }

    private static async Task<IResult> DeleteOverrideAsync(HttpContext http, ICatalogueOverrideAdmin overrides, ITenantRegistry tenants, string identifier, string entryId)
    {
        var audit = http.GetAdminAudit();
        audit.Target["identifier"] = identifier;
        audit.Target["entryId"] = entryId;
        await overrides.DeleteAsync(TenantOf(tenants, identifier), entryId, http.GetAdminCaller().Actor, http.RequestAborted);
        return Results.NoContent();
    }

    /// <summary>The tenant as the running service knows it: 404 when there is none, 409 when it is not enabled.</summary>
    internal static TenantContext TenantOf(ITenantRegistry tenants, string identifier)
    {
        if (!tenants.TryResolve(identifier, out var entry) || entry.Status == TenantStatus.Deleted)
        {
            throw new TenantAdminException(TenantAdminError.NotFound, "There is no tenant with this identifier.");
        }

        return entry.Status == TenantStatus.Enabled
            ? TenantContext.ForBackgroundWork(entry)
            : throw new TenantAdminException(TenantAdminError.Conflict, "The tenant is not enabled.");
    }

    private static bool Flag(IFormCollection form, string name, List<FieldIssue> issues)
    {
        if (form[name] is not [{ Length: > 0 } text])
        {
            return false;
        }

        if (bool.TryParse(text, out var value))
        {
            return value;
        }

        issues.Add(new(name, "must be true or false"));
        return false;
    }

    /// <summary>E14 §5.2: the database of the tenant could not be checked, so nothing was stored or activated (TC-ADM-013).</summary>
    private static IResult TenantDbUnavailable() => AdminResults.Error(new ApiError(
        StatusCodes.Status503ServiceUnavailable, TenantDbUnavailableException.ErrorCode, "The database of the tenant cannot be reached; nothing was changed."));
}

/// <summary>The form of <c>POST /admin/v1/catalogue/versions</c>.</summary>
/// <param name="Bundle">The zip of the catalogue files with <c>manifest.json</c>, at most 10 MB.</param>
/// <param name="ValidateTenantId">Check the views of this tenant (tn_...) first.</param>
/// <param name="DryRun">Store the version as Validated and do not activate it.</param>
/// <param name="Force">Activate even when the check against the tenant found issues.</param>
internal sealed record PublishForm(IFormFile Bundle, string? ValidateTenantId, bool? DryRun, bool? Force);

/// <summary>The body of <c>POST /admin/v1/catalogue/validate</c>.</summary>
/// <param name="TenantId">Public identifier of the tenant (tn_...).</param>
/// <param name="Version">A stored version; the Active one (or the files) when left out.</param>
internal sealed record ValidateInput(string? TenantId, string? Version);

/// <summary>The body of <c>PUT …/catalogue-overrides/{entryId}</c> (E06 §3.5): only these three fields can differ per tenant.</summary>
internal sealed record OverrideInput(bool? Enabled, OverrideSynonyms? Synonyms, IReadOnlyDictionary<string, string>? ValueSynonyms);
