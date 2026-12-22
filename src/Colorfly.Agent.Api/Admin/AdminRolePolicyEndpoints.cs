using System.Text.Json;
using System.Text.Json.Nodes;
using Colorfly.Agent.Api.Chat;
using Colorfly.Agent.Core.Audit;
using Colorfly.Agent.Core.Tenancy;

namespace Colorfly.Agent.Api.Admin;

/// <summary>
/// The role policy of a tenant and its ADMIN allow-list (E14 §3.11, DR-0233, DR-0234). The same <see cref="IRolePolicyAdmin"/>
/// and <see cref="ITenantAdmin"/> as <c>colorfly-admin role-policy ...</c>; changes reach new runs with the next refresh of
/// the registry, within 60 s.
/// </summary>
internal static class AdminRolePolicyEndpoints
{
    private const string Area = "role_policy";

    public static void MapAdminRolePolicy(this RouteGroupBuilder admin)
    {
        admin.MapGet("/tenants/{identifier}/role-policy", ShowAsync)
            .AdminAction(Area, "show", "The effective policy: one row per portal role")
            .Produces<IReadOnlyList<RolePolicyView>>()
            .AdminErrors(404, 503);
        admin.MapPut("/tenants/{identifier}/role-policy/{role}", SetAsync)
            .AdminAction(Area, "set", "Change the row of a role; fields left out keep their value")
            .Accepts<RoleGrantInput>("application/json")
            .Produces<RolePolicyView>()
            .AdminErrors(400, 404, 503);
        admin.MapDelete("/tenants/{identifier}/role-policy/{role}", ResetAsync)
            .AdminAction(Area, "reset", "Return the row of a role to the default; the allow-list stays")
            .Produces<RolePolicyView>()
            .AdminErrors(400, 404, 503);
        admin.MapGet("/tenants/{identifier}/role-policy/admins", AdminsAsync)
            .AdminAction(Area, "admins_list", "The user codes that may use the role ADMIN")
            .Produces<AllowListView>()
            .AdminErrors(404, 503);
        admin.MapPost("/tenants/{identifier}/role-policy/admins", AddAdminAsync)
            .AdminAction(Area, "admins_add", "Put a user code on the ADMIN allow-list")
            .Accepts<AllowListInput>("application/json")
            .Produces<AllowListView>()
            .AdminErrors(400, 404, 503);
        admin.MapDelete("/tenants/{identifier}/role-policy/admins/{userCode}", RemoveAdminAsync)
            .AdminAction(Area, "admins_remove", "Take a user code off the ADMIN allow-list")
            .Produces<AllowListView>()
            .AdminErrors(400, 404, 503);
    }

    private static async Task<IResult> ShowAsync(HttpContext http, IRolePolicyAdmin policies, string identifier)
    {
        http.GetAdminAudit().Target["identifier"] = identifier;
        var policy = await policies.GetPolicyAsync(identifier, http.RequestAborted);
        return AdminResults.Ok(policy.Rows.Select(RolePolicyView.Of).ToList());
    }

    private static async Task<IResult> SetAsync(HttpContext http, IRolePolicyAdmin policies, string identifier, string role)
    {
        var audit = http.GetAdminAudit();
        audit.Target["identifier"] = identifier;
        audit.Target["role"] = role;
        var (body, error) = await ReadObjectAsync(http.Request);
        if (error is not null)
        {
            return AdminResults.Error(error);
        }

        if (ChangeOf(body!, out var change) is { } invalid)
        {
            return AdminResults.Error(invalid);
        }

        var before = (await policies.GetPolicyAsync(identifier, http.RequestAborted)).Find(role);
        var row = await policies.SetPolicyAsync(identifier, role, change, http.GetAdminCaller().Actor, http.RequestAborted);
        audit.ChangedFields = ChangedFields(before, row);
        if (audit.ChangedFields.Count == 0 && before?.Source == row.Source)
        {
            audit.Outcome = AuditOutcome.NoOp;
        }

        return AdminResults.Ok(RolePolicyView.Of(row));
    }

    private static async Task<IResult> ResetAsync(HttpContext http, IRolePolicyAdmin policies, string identifier, string role)
    {
        var audit = http.GetAdminAudit();
        audit.Target["identifier"] = identifier;
        audit.Target["role"] = role;
        var before = (await policies.GetPolicyAsync(identifier, http.RequestAborted)).Find(role);
        var rows = await policies.ResetPolicyAsync(identifier, role, http.GetAdminCaller().Actor, http.RequestAborted);
        var row = rows.Single(r => r.Role == role);
        audit.ChangedFields = ChangedFields(before, row);
        if (before?.Source != RolePolicySource.Tenant)
        {
            audit.Outcome = AuditOutcome.NoOp;
        }

        return AdminResults.Ok(RolePolicyView.Of(row));
    }

    private static async Task<IResult> AdminsAsync(HttpContext http, ITenantAdmin tenants, string identifier)
    {
        http.GetAdminAudit().Target["identifier"] = identifier;
        var tenant = await tenants.GetAsync(identifier, http.RequestAborted);
        return tenant.Status == TenantStatus.Deleted
            ? throw new TenantAdminException(TenantAdminError.NotFound, "There is no tenant with this identifier.")
            : AdminResults.Ok(new AllowListView(tenant.Settings.AdminAllowList));
    }

    private static async Task<IResult> AddAdminAsync(HttpContext http, ITenantAdmin tenants, string identifier)
    {
        http.GetAdminAudit().Target["identifier"] = identifier;
        var (input, error) = await AdminResults.ReadAsync<AllowListInput>(http.Request);
        if (error is not null)
        {
            return AdminResults.Error(error);
        }

        var before = (await tenants.GetAsync(identifier, http.RequestAborted)).Settings.AdminAllowList;
        var codes = await tenants.ChangeAdminAllowListAsync(identifier, input!.UserCode ?? "", add: true, http.GetAdminCaller().Actor, http.RequestAborted);
        if (before.Count == codes.Count)
        {
            http.GetAdminAudit().Outcome = AuditOutcome.NoOp;
        }

        return AdminResults.Ok(new AllowListView(codes));
    }

    private static async Task<IResult> RemoveAdminAsync(HttpContext http, ITenantAdmin tenants, string identifier, string userCode)
    {
        http.GetAdminAudit().Target["identifier"] = identifier;
        var codes = await tenants.ChangeAdminAllowListAsync(identifier, userCode, add: false, http.GetAdminCaller().Actor, http.RequestAborted);
        return AdminResults.Ok(new AllowListView(codes));
    }

    /// <summary>The body as a JSON object: its fields have more than one type, so it is not bound to a record.</summary>
    private static async Task<(JsonObject? Body, ApiError? Error)> ReadObjectAsync(HttpRequest request)
    {
        if (request.ContentLength is 0 or null && request.Headers.TransferEncoding.Count == 0)
        {
            return (null, AdminResults.Invalid("body", "a JSON object is required"));
        }

        try
        {
            return await JsonNode.ParseAsync(request.Body, cancellationToken: request.HttpContext.RequestAborted) is JsonObject body
                ? (body, null)
                : (null, AdminResults.Invalid("body", "must be a JSON object"));
        }
        catch (JsonException)
        {
            return (null, AdminResults.Invalid("body", "is not valid JSON"));
        }
    }

    /// <summary>Reads <c>tiers</c>, <c>piiUnmasked</c> and <c>catalogueVisibility</c>; the rules of BR-ADM-E14-24 come after.</summary>
    private static ApiError? ChangeOf(JsonObject body, out RolePolicyChange change)
    {
        change = new RolePolicyChange();
        var issues = new List<FieldIssue>();
        foreach (var (name, _) in body)
        {
            if (name is not ("tiers" or "piiUnmasked" or "catalogueVisibility"))
            {
                issues.Add(new(name, "is not a field of the role policy"));
            }
        }

        IReadOnlyList<int>? tiers = null;
        if (body["tiers"] is { } tiersNode)
        {
            if (tiersNode is JsonArray array && array.All(t => t is JsonValue v && v.TryGetValue<int>(out _)))
            {
                tiers = [.. array.Select(t => t!.GetValue<int>())];
            }
            else
            {
                issues.Add(new("tiers", "must be a list of the tiers 1, 2 and 3"));
            }
        }

        bool? pii = null;
        if (body["piiUnmasked"] is { } piiNode)
        {
            if (piiNode is JsonValue value && value.TryGetValue<bool>(out var flag))
            {
                pii = flag;
            }
            else
            {
                issues.Add(new("piiUnmasked", "must be true or false"));
            }
        }

        CatalogueVisibility? catalogue = null;
        switch (body["catalogueVisibility"])
        {
            case null:
                break;
            case JsonValue all when all.TryGetValue<string>(out var text) && text == "all":
                catalogue = CatalogueVisibility.All;
                break;
            case JsonArray tags when tags.All(t => t is JsonValue v && v.TryGetValue<string>(out _)):
                catalogue = CatalogueVisibility.Of([.. tags.Select(t => t!.GetValue<string>())]);
                break;
            default:
                issues.Add(new("catalogueVisibility", "must be \"all\" or a list of catalogue tags"));
                break;
        }

        change = new RolePolicyChange { Tiers = tiers, PiiUnmasked = pii, Catalogue = catalogue };
        return issues.Count == 0 ? null : ApiError.Invalid(issues);
    }

    private static List<string> ChangedFields(RolePolicyRow? before, RolePolicyRow after)
    {
        var fields = new List<string>();
        if (before is null || !before.Tiers.SequenceEqual(after.Tiers))
        {
            fields.Add("tiers");
        }

        if (before is null || before.PiiUnmasked != after.PiiUnmasked)
        {
            fields.Add("piiUnmasked");
        }

        if (before is null || before.Catalogue != after.Catalogue)
        {
            fields.Add("catalogueVisibility");
        }

        return fields;
    }
}

/// <summary>Body of PUT <c>/role-policy/{role}</c>, for the description; the endpoint reads it field by field.</summary>
/// <param name="Tiers">Subset of 1, 2 and 3; 1 is always in it.</param>
/// <param name="PiiUnmasked">Only ADMIN may see names, phones and addresses unmasked.</param>
/// <param name="CatalogueVisibility"><c>"all"</c> or a list of catalogue tags.</param>
internal sealed record RoleGrantInput(IReadOnlyList<int>? Tiers, bool? PiiUnmasked, JsonElement? CatalogueVisibility);

internal sealed record AllowListInput(string? UserCode);

internal sealed record AllowListView(IReadOnlyList<string> UserCodes);
