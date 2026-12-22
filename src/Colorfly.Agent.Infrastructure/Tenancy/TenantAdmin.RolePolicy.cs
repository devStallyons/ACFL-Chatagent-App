using Colorfly.Agent.Core.Audit;
using Colorfly.Agent.Core.Tenancy;

namespace Colorfly.Agent.Infrastructure.Tenancy;

/// <summary>
/// The role policy of a tenant (E14 §3.11 steps 1-4): stored in <c>settings_json.rolePolicy.roles</c> of the registry row,
/// so a change reaches the runs with the next refresh of the registry (within 60 s, FR-TEN-011), like every setting.
/// </summary>
internal sealed partial class TenantAdmin
{
    private const string PolicyChanged = "role_policy.changed";

    public Task<RolePolicy> GetPolicyAsync(string identifier, CancellationToken ct) => TranslateAsync(() =>
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(PolicyRow(store.Find(identifier)).Settings.RolePolicy);
    });

    public Task<RolePolicyRow> SetPolicyAsync(string identifier, string role, RolePolicyChange change, Actor actor, CancellationToken ct) => TranslateAsync(async () =>
    {
        ArgumentNullException.ThrowIfNull(change);
        var rules = new TenantRules();
        rules.Actor(actor);
        rules.ThrowIfInvalid();

        using var registry = store.BeginChange();
        var row = ToChange(PolicyRow(registry.ReadAll().FirstOrDefault(r => r.Identifier == identifier)));
        var present = row.Settings.RolePolicy;
        if (RolePolicyRules.Check(role, change, present) is { Count: > 0 } errors)
        {
            throw new TenantAdminException(TenantAdminError.ValidationFailed, "Nothing was changed.") { Fields = errors };
        }

        var before = present.For(role);
        var grant = before.Apply(change);
        var changed = Event(PolicyChanged, row, actor, ("role", role), ("change", "set"), ("old", Values(before)), ("new", Values(grant, RolePolicySource.Tenant)));
        if (before.Source == RolePolicySource.Tenant && present.Overrides[role].Equals(grant))
        {
            await audit.WriteEventAsync(changed with { Outcome = AuditOutcome.NoOp }, ct);
            return before;
        }

        row.SetRoleGrant(role, grant);
        await SaveAsync(registry, row, actor, changed, ct);
        return row.Settings.RolePolicy.For(role);
    });

    public Task<IReadOnlyList<RolePolicyRow>> ResetPolicyAsync(string identifier, string? role, Actor actor, CancellationToken ct) => TranslateAsync<IReadOnlyList<RolePolicyRow>>(async () =>
    {
        var rules = new TenantRules();
        rules.Actor(actor);
        rules.ThrowIfInvalid();
        if (role is not null && !Core.Runs.PortalRoles.IsKnown(role))
        {
            throw new TenantAdminException(TenantAdminError.ValidationFailed, "Nothing was changed.")
            {
                Fields = [new("role", $"{RolePolicyRules.UnknownRole}: must be one of {string.Join(", ", Core.Runs.PortalRoles.All)}")],
            };
        }

        using var registry = store.BeginChange();
        var row = ToChange(PolicyRow(registry.ReadAll().FirstOrDefault(r => r.Identifier == identifier)));
        var present = row.Settings.RolePolicy;
        IReadOnlyList<string> roles = role is null ? [.. present.Overrides.Keys] : present.Overrides.ContainsKey(role) ? [role] : [];
        var changed = Event(
            PolicyChanged,
            row,
            actor,
            ("role", role ?? "all"),
            ("change", "reset"),
            ("old", roles.ToDictionary(r => r, r => Values(present.For(r)))),
            ("new", roles.ToDictionary(r => r, r => Values(RolePolicy.DefaultOf(r), RolePolicySource.Default))));
        if (roles.Count == 0)
        {
            await audit.WriteEventAsync(changed with { Outcome = AuditOutcome.NoOp }, ct);
        }
        else
        {
            foreach (var reset in roles)
            {
                row.SetRoleGrant(reset, null);
            }

            await SaveAsync(registry, row, actor, changed, ct);
        }

        var after = row.Settings.RolePolicy;
        return role is null ? after.Rows : [after.For(role)];
    });

    /// <summary>A deleted tenant has no policy to read or change.</summary>
    private static TenantRow PolicyRow(TenantRow? row) => row is null or { Status: TenantStatus.Deleted } ? throw NotFound() : row;

    private static Dictionary<string, object?> Values(RolePolicyRow row) => Values(row.Grant, row.Source);

    /// <summary>Old and new values of <c>role_policy.changed</c>: the policy holds no secret.</summary>
    private static Dictionary<string, object?> Values(RoleGrant grant, RolePolicySource source) => new()
    {
        ["tiers"] = grant.Tiers,
        ["piiUnmasked"] = grant.PiiUnmasked,
        ["catalogueVisibility"] = grant.Catalogue.Tags is { } tags ? tags : "all",
        ["source"] = source == RolePolicySource.Tenant ? "tenant" : "default",
    };
}
