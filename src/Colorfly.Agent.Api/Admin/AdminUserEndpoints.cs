using Colorfly.Agent.Core.Admin;
using Colorfly.Agent.Core.Runs;
using Colorfly.Agent.Core.Users;

namespace Colorfly.Agent.Api.Admin;

/// <summary>The users a tenant's apps have sent (E14 §3.9): the same <see cref="ITenantUserAdmin"/> as <c>colorfly-admin users ...</c>.</summary>
internal static class AdminUserEndpoints
{
    private const string Area = "user";

    public static void MapAdminUsers(this RouteGroupBuilder admin)
    {
        admin.MapGet("/tenants/{identifier}/users", ListAsync)
            .AdminAction(Area, "list", "List the users of a tenant, paged; filter by status and last role")
            .Produces<AdminPage<UserView>>()
            .AdminErrors(400, 404, 409, 503);
        admin.MapPost("/tenants/{identifier}/users/{userId}/block", BlockAsync)
            .AdminAction(Area, "block", "Refuse the next requests of a user (403 USER_BLOCKED) and pause their schedules")
            .Accepts<BlockInput>("application/json")
            .Produces<UserView>()
            .AdminErrors(400, 404, 409, 503);
        admin.MapPost("/tenants/{identifier}/users/{userId}/unblock", UnblockAsync)
            .AdminAction(Area, "unblock", "Let a blocked user ask again; schedules paused by the block resume")
            .Produces<UserView>()
            .AdminErrors(404, 409, 503);
    }

    private static async Task<IResult> ListAsync(
        HttpContext http, ITenantUserAdmin users, string identifier, string? status, string? role, string? page, string? pageSize)
    {
        if (AdminResults.Paging(page, pageSize, out var number, out var size) is { } error)
        {
            return AdminResults.Error(error);
        }

        TenantUserStatus? wanted = null;
        if (!string.IsNullOrEmpty(status))
        {
            if (!Enum.TryParse<TenantUserStatus>(status, ignoreCase: true, out var parsed) || !Enum.IsDefined(parsed))
            {
                return AdminResults.Error(AdminResults.Invalid("status", "must be Active or Blocked"));
            }

            wanted = parsed;
        }

        if (!string.IsNullOrEmpty(role) && !PortalRoles.IsKnown(role))
        {
            return AdminResults.Error(AdminResults.Invalid("role", "must be a portal role, such as SH or TSE"));
        }

        var tenant = await AdminTenantScope.ContextAsync(http, identifier);
        var all = await users.ListAsync(tenant, wanted, string.IsNullOrEmpty(role) ? null : role, http.RequestAborted);
        return AdminResults.Ok(AdminPaging.Of([.. all.Select(UserView.Of)], number, size));
    }

    private static async Task<IResult> BlockAsync(HttpContext http, ITenantUserAdmin users, string identifier, string userId)
    {
        var (input, error) = await AdminResults.ReadAsync<BlockInput>(http.Request);
        if (error is not null)
        {
            return AdminResults.Error(error);
        }

        var tenant = await AdminTenantScope.ContextAsync(http, identifier);
        http.GetAdminAudit().Target["userId"] = userId;
        return AdminResults.Ok(UserView.Of(await users.BlockAsync(tenant, userId, input!.Reason ?? "", http.GetAdminCaller().Actor, http.RequestAborted)));
    }

    private static async Task<IResult> UnblockAsync(HttpContext http, ITenantUserAdmin users, string identifier, string userId)
    {
        var tenant = await AdminTenantScope.ContextAsync(http, identifier);
        http.GetAdminAudit().Target["userId"] = userId;
        return AdminResults.Ok(UserView.Of(await users.UnblockAsync(tenant, userId, http.GetAdminCaller().Actor, http.RequestAborted)));
    }
}

/// <param name="Reason">Why, 1-500 characters; kept with the block.</param>
internal sealed record BlockInput(string? Reason);

/// <summary>A user as the CLI shows it (<c>users list --output json</c>), with the status as text.</summary>
/// <param name="UserId">User code or dealer code.</param>
/// <param name="LastRole">Role of the last run.</param>
/// <param name="FirstSeenAt">Start of the first run.</param>
/// <param name="LastSeenAt">Start of the last run.</param>
/// <param name="Status"><c>Active</c> or <c>Blocked</c>.</param>
/// <param name="Runs30Days">Runs of the last 30 days, without those of an evaluation.</param>
/// <param name="Clients">Kinds of apps of these runs; null without a run.</param>
/// <param name="BlockedReason">Why the user is blocked.</param>
/// <param name="BlockedBy">Who blocked the user.</param>
/// <param name="BlockedAt">When.</param>
internal sealed record UserView(
    string UserId, string LastRole, DateTimeOffset FirstSeenAt, DateTimeOffset LastSeenAt, string Status, int Runs30Days, string? Clients,
    string? BlockedReason, string? BlockedBy, DateTimeOffset? BlockedAt)
{
    public static UserView Of(TenantUser user) => new(
        user.UserId, user.LastRole, user.FirstSeenAt, user.LastSeenAt, user.Status.ToString(), user.Runs30Days, user.Clients, user.BlockedReason, user.BlockedBy, user.BlockedAt);
}
