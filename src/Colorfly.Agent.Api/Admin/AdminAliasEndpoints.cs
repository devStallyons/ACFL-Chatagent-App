using System.Globalization;
using System.Text;
using Colorfly.Agent.Api.Chat;
using Colorfly.Agent.Core.Admin;
using Colorfly.Agent.Core.Places;
using Colorfly.Agent.Core.Tenancy;

namespace Colorfly.Agent.Api.Admin;

/// <summary>
/// The place names of a tenant (E14 §3.12, E06 §3.9): the same <see cref="IPlaceAliasAdmin"/> as <c>colorfly-admin alias ...</c>.
/// Codes are checked against the tenant database; when it cannot be reached the answer is 503 and nothing is stored.
/// </summary>
internal static class AdminAliasEndpoints
{
    /// <summary>The CLI reads files of up to 2 MB too.</summary>
    internal const int MaxFileBytes = 2 * 1024 * 1024;

    private const string Area = "alias";
    private const string All = "/tenants/{identifier}/place-aliases";

    public static void MapAdminAliases(this RouteGroupBuilder admin)
    {
        admin.MapGet(All, ListAsync)
            .AdminAction(Area, "list", "List the place names of a tenant, paged; filter by target type or text")
            .Produces<AdminPage<AliasView>>()
            .AdminErrors(400, 404, 409, 503);
        admin.MapPost(All, AddAsync)
            .AdminAction(Area, "create", "Add a place name; its code must exist in the tenant database")
            .Accepts<PlaceAliasInput>("application/json")
            .Produces<AliasView>(StatusCodes.Status201Created)
            .AdminErrors(400, 404, 409, 422, 503);
        admin.MapPost(All + ":import", ImportAsync)
            .AdminAction(Area, "import", "Import a CSV file of place names: all rows or none (DR-0236)")
            .Accepts<AliasImportForm>("multipart/form-data")
            .Produces<AliasImportView>()
            .AdminErrors(400, 404, 409, 422, 503)
            .DisableAntiforgery();
        admin.MapPatch(All + "/{aliasId}", UpdateAsync)
            .AdminAction(Area, "update", "Change the given fields of a place name")
            .Accepts<PlaceAliasInput>("application/json")
            .Produces<AliasView>()
            .AdminErrors(400, 404, 409, 422, 503);
        admin.MapDelete(All + "/{aliasId}", DeleteAsync)
            .AdminAction(Area, "delete", "Delete a place name")
            .Produces(StatusCodes.Status204NoContent)
            .AdminErrors(404, 409, 503);
    }

    private static async Task<IResult> ListAsync(
        HttpContext http, IPlaceAliasAdmin aliases, string identifier, string? targetType, string? search, string? page, string? pageSize)
    {
        if (AdminResults.Paging(page, pageSize, out var number, out var size) is { } error)
        {
            return AdminResults.Error(error);
        }

        if (!string.IsNullOrEmpty(targetType) && !PlaceTargets.All.Contains(targetType, StringComparer.Ordinal))
        {
            return AdminResults.Error(AdminResults.Invalid("targetType", "must be sh_branch, state or dealer_code_prefix"));
        }

        var tenant = await AdminTenantScope.ContextAsync(http, identifier);
        var found = (await aliases.ListAsync(tenant, http.RequestAborted))
            .Where(alias => (string.IsNullOrEmpty(targetType) || alias.TargetType == targetType)
                && (string.IsNullOrEmpty(search) || new[] { alias.Alias, alias.TargetCode, alias.Label }.Any(text => text?.Contains(search, StringComparison.OrdinalIgnoreCase) == true)))
            .Select(AliasView.Of)
            .ToList();
        return AdminResults.Ok(AdminPaging.Of(found, number, size));
    }

    private static async Task<IResult> AddAsync(HttpContext http, IPlaceAliasAdmin aliases, string identifier)
    {
        var (input, error) = await AdminResults.ReadAsync<PlaceAliasInput>(http.Request);
        if (error is not null)
        {
            return AdminResults.Error(error);
        }

        var tenant = await AdminTenantScope.ContextAsync(http, identifier);
        var alias = await aliases.AddAsync(tenant, input!, http.GetAdminCaller().Actor, http.RequestAborted);
        http.GetAdminAudit().Target["aliasId"] = alias.Id;
        http.Response.Headers.Location = $"{AdminPipeline.Prefix}/tenants/{identifier}/place-aliases/{alias.Id}";
        return AdminResults.Ok(AliasView.Of(alias), StatusCodes.Status201Created);
    }

    private static async Task<IResult> ImportAsync(HttpContext http, IPlaceAliasAdmin aliases, string identifier, string? dryRun)
    {
        if (!http.Request.HasFormContentType)
        {
            return AdminResults.Error(AdminResults.Invalid("file", "send the CSV file as the part 'file' of multipart/form-data"));
        }

        var form = await http.Request.ReadFormAsync(http.RequestAborted);
        if (form.Files.GetFile("file") is not { } file || file.Length > MaxFileBytes)
        {
            return AdminResults.Error(AdminResults.Invalid("file", "a CSV file of up to 2 MB is required in the part 'file'"));
        }

        var dryRunText = string.IsNullOrEmpty(dryRun) ? form["dryRun"].ToString() : dryRun;
        var isDryRun = false;
        if (!string.IsNullOrEmpty(dryRunText) && !bool.TryParse(dryRunText, out isDryRun))
        {
            return AdminResults.Error(AdminResults.Invalid("dryRun", "must be true or false"));
        }

        string csv;
        using (var reader = new StreamReader(file.OpenReadStream(), Encoding.UTF8, detectEncodingFromByteOrderMarks: true))
        {
            csv = await reader.ReadToEndAsync(http.RequestAborted);
        }

        var tenant = await AdminTenantScope.ContextAsync(http, identifier);
        var report = await aliases.ImportAsync(tenant, csv, isDryRun, http.GetAdminCaller().Actor, http.RequestAborted);
        var audit = http.GetAdminAudit();
        audit.Target["dryRun"] = isDryRun;
        audit.Target["accepted"] = report.Accepted;
        audit.Target["rejected"] = report.Rejected.Count;
        if (report.Rejected.Count > 0)
        {
            // All or nothing (DR-0236): the same report as the CLI, one detail per rejected row.
            return AdminResults.Error(ApiError.Invalid([.. report.Rejected.Select(row => new FieldIssue(string.Create(CultureInfo.InvariantCulture, $"line {row.Line}"), row.Reason))]));
        }

        return AdminResults.Ok(AliasImportView.Of(report));
    }

    private static async Task<IResult> UpdateAsync(HttpContext http, IPlaceAliasAdmin aliases, string identifier, string aliasId)
    {
        var (input, error) = await AdminResults.ReadAsync<PlaceAliasInput>(http.Request);
        if (error is not null)
        {
            return AdminResults.Error(error);
        }

        var (tenant, id) = await AliasAsync(http, identifier, aliasId);
        var alias = await aliases.UpdateAsync(tenant, id, input!, http.GetAdminCaller().Actor, http.RequestAborted);
        http.GetAdminAudit().ChangedFields = [.. new (string Name, object? Value)[]
        {
            ("alias", input!.Alias), ("language", input.Language), ("targetType", input.TargetType), ("targetCode", input.TargetCode), ("label", input.Label),
        }.Where(field => field.Value is not null).Select(field => field.Name)];
        return AdminResults.Ok(AliasView.Of(alias));
    }

    private static async Task<IResult> DeleteAsync(HttpContext http, IPlaceAliasAdmin aliases, string identifier, string aliasId)
    {
        var (tenant, id) = await AliasAsync(http, identifier, aliasId);
        await aliases.DeleteAsync(tenant, id, http.GetAdminCaller().Actor, http.RequestAborted);
        return Results.NoContent();
    }

    private static async Task<(TenantContext Tenant, Guid Id)> AliasAsync(HttpContext http, string identifier, string aliasId)
    {
        var tenant = await AdminTenantScope.ContextAsync(http, identifier);
        http.GetAdminAudit().Target["aliasId"] = aliasId;
        return Guid.TryParseExact(aliasId, "D", out var id)
            ? (tenant, id)
            : throw new TenantAdminException(TenantAdminError.NotFound, "The tenant has no place name with this id.");
    }
}

/// <param name="AliasId">Id of the row.</param>
/// <param name="Alias">The name as it was entered.</param>
/// <param name="Language"><c>en</c>, <c>hi</c> or <c>hinglish</c>.</param>
/// <param name="TargetType"><c>sh_branch</c>, <c>state</c> or <c>dealer_code_prefix</c>.</param>
/// <param name="TargetCode">The code, as the data spells it.</param>
/// <param name="Label">Shown to the user; null shows the alias.</param>
/// <param name="UpdatedBy">Who made the last change.</param>
/// <param name="UpdatedAt">When.</param>
internal sealed record AliasView(
    Guid AliasId, string Alias, string Language, string TargetType, string TargetCode, string? Label, string? UpdatedBy, DateTimeOffset? UpdatedAt)
{
    public static AliasView Of(PlaceAlias alias) =>
        new(alias.Id, alias.Alias, alias.Language, alias.TargetType, alias.TargetCode, alias.Label, alias.UpdatedBy, alias.UpdatedAt);
}

/// <param name="Accepted">Rows without a mistake.</param>
/// <param name="Rejected">Empty in a successful answer: a rejected row makes it 400 with the rows as details.</param>
/// <param name="Stored">True when the rows were stored; false for a dry run.</param>
internal sealed record AliasImportView(int Accepted, IReadOnlyList<RejectedAlias> Rejected, bool Stored)
{
    public static AliasImportView Of(PlaceAliasImport report) => new(report.Accepted, report.Rejected, report.Stored > 0);
}

/// <summary>The form of the import, for the description.</summary>
/// <param name="File">CSV with the columns <c>alias,language,targetType,targetCode,label</c>, up to 2 MB.</param>
/// <param name="DryRun">True to check only; also as the query parameter <c>dryRun</c>.</param>
internal sealed record AliasImportForm(IFormFile File, bool? DryRun);
