using Colorfly.Agent.Core.Tenancy;

namespace Colorfly.Agent.Core.Runs;

/// <summary>
/// The tenant and the user a request works for. Every read and write of conversation data is limited to them
/// (BR-CONV-E04-01). It only comes from the authenticated request, never from a body field or a tool argument.
/// </summary>
/// <param name="Tenant">The authenticated tenant.</param>
/// <param name="UserId">USER_CODE, or the DealerCode for role <c>DEALER</c>. Compared exactly, with case.</param>
/// <param name="Role">One of <see cref="PortalRoles"/>, as the app claims it. It gives no right to any row by itself (FR-SEC-013).</param>
/// <param name="Client">Platform and app version, for example <c>android/2.7.0</c>.</param>
public sealed record TenantUserContext(TenantContext Tenant, string UserId, string Role, string Client)
{
    public Guid TenantId => Tenant.TenantId;

    /// <summary>Who vouches for user and role: the app. User tokens replace this in R1 (DR-0069).</summary>
    public const string UserAssertion = "app";
}
