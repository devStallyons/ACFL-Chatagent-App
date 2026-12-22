using System.Text.RegularExpressions;
using Colorfly.Agent.Core.Runs;

namespace Colorfly.Agent.Core.Tenancy;

/// <summary>Where the row of a role comes from.</summary>
public enum RolePolicySource
{
    /// <summary>The default of DR-0233.</summary>
    Default,

    /// <summary>An override stored in <c>settings_json.rolePolicy.roles</c> of the tenant.</summary>
    Tenant,
}

/// <summary>Which catalogue entries a role may see: all, or those with one of the tags.</summary>
/// <param name="Tags">Null for all entries.</param>
public sealed record CatalogueVisibility(IReadOnlyList<string>? Tags)
{
    public static CatalogueVisibility All { get; } = new((IReadOnlyList<string>?)null);

    public bool IsAll => Tags is null;

    public static CatalogueVisibility Of(IReadOnlyList<string> tags) => new(tags);

    public bool Equals(CatalogueVisibility? other) =>
        other is not null && (Tags is null ? other.Tags is null : other.Tags is not null && Tags.SequenceEqual(other.Tags, StringComparer.Ordinal));

    public override int GetHashCode() => Tags is null ? 0 : Tags.Aggregate(17, (hash, tag) => (hash * 31) + StringComparer.Ordinal.GetHashCode(tag));
}

/// <summary>What a tenant grants a portal role: an override of the default row.</summary>
/// <param name="Tiers">Sorted subset of 1, 2 and 3; always with 1.</param>
/// <param name="PiiUnmasked">True shows PII-flagged columns unmasked (FR-SEC-005); only <c>ADMIN</c> may have it.</param>
/// <param name="Catalogue">The catalogue entries the role may see.</param>
public sealed record RoleGrant(IReadOnlyList<int> Tiers, bool PiiUnmasked, CatalogueVisibility Catalogue)
{
    public bool Equals(RoleGrant? other) =>
        other is not null && Tiers.SequenceEqual(other.Tiers) && PiiUnmasked == other.PiiUnmasked && Catalogue.Equals(other.Catalogue);

    public override int GetHashCode() => HashCode.Combine(string.Join(',', Tiers), PiiUnmasked, Catalogue);
}

/// <summary>The effective policy of one portal role in one tenant (E14 §3.11 step 1).</summary>
/// <param name="Role">One of <see cref="PortalRoles.All"/>.</param>
/// <param name="Tiers">The tiers the role may use; without 3 while the tenant disables Tier 3.</param>
/// <param name="PiiUnmasked">Whether PII-flagged columns are shown unmasked to the role (E15 FR-SEC-005, BR-SEC-E15-08).</param>
/// <param name="Catalogue">The catalogue entries the role may see.</param>
/// <param name="Source">Default or tenant override.</param>
public sealed record RolePolicyRow(string Role, IReadOnlyList<int> Tiers, bool PiiUnmasked, CatalogueVisibility Catalogue, RolePolicySource Source)
{
    public bool MayUse(int tier) => Tiers.Contains(tier);

    /// <summary>The grant after a change; fields the change leaves out stay as they are.</summary>
    public RoleGrant Apply(RolePolicyChange change)
    {
        ArgumentNullException.ThrowIfNull(change);
        return new(change.Tiers is { } tiers ? [.. tiers.Distinct().Order()] : Tiers, change.PiiUnmasked ?? PiiUnmasked, change.Catalogue ?? Catalogue);
    }

    public RoleGrant Grant => new(Tiers, PiiUnmasked, Catalogue);
}

/// <summary>A change of one role (<c>role-policy set</c>, <c>PUT …/role-policy/{role}</c>); null fields stay as they are.</summary>
public sealed record RolePolicyChange
{
    public IReadOnlyList<int>? Tiers { get; init; }

    public bool? PiiUnmasked { get; init; }

    public CatalogueVisibility? Catalogue { get; init; }

    public bool IsEmpty => Tiers is null && PiiUnmasked is null && Catalogue is null;
}

/// <summary>
/// The role policy of a tenant (E14 §3.11, DR-0233): tiers, PII access and catalogue visibility per portal role, the
/// defaults of DR-0233 overlaid with the overrides of the tenant. It travels in <see cref="TenantSettings.RolePolicy"/>, so
/// every run reads the policy of its registry generation (refreshed within 60 s, FR-TEN-011). Scope rules are not part of
/// it (FR-SEC-013), and the ADMIN allow-list is <see cref="TenantSettings.AdminAllowList"/>.
/// </summary>
public sealed class RolePolicy
{
    /// <summary>The roles that may be granted Tier 3 (BR-ADM-E14-24).</summary>
    public static readonly IReadOnlyList<string> Tier3Capable = ["ADMIN", "SH", "BM", "ZM", "ZSM"];

    private readonly Dictionary<string, RolePolicyRow> rows;

    public RolePolicy(IReadOnlyDictionary<string, RoleGrant> overrides, bool tier3Enabled)
    {
        ArgumentNullException.ThrowIfNull(overrides);
        Overrides = PortalRoles.All.Where(overrides.ContainsKey).ToDictionary(role => role, role => overrides[role], StringComparer.Ordinal);
        Tier3Enabled = tier3Enabled;
        rows = PortalRoles.All.ToDictionary(
            role => role,
            role =>
            {
                var (grant, source) = Overrides.TryGetValue(role, out var stored) ? (stored, RolePolicySource.Tenant) : (DefaultOf(role), RolePolicySource.Default);
                IReadOnlyList<int> tiers = tier3Enabled ? grant.Tiers : [.. grant.Tiers.Where(tier => tier != 3)];
                return new RolePolicyRow(role, tiers, grant.PiiUnmasked, grant.Catalogue, source);
            },
            StringComparer.Ordinal);
    }

    /// <summary>DR-0233 for a tenant with Tier 3 on.</summary>
    public static RolePolicy Default { get; } = new(new Dictionary<string, RoleGrant>(), tier3Enabled: true);

    /// <summary>The stored overrides, by role.</summary>
    public IReadOnlyDictionary<string, RoleGrant> Overrides { get; }

    public bool Tier3Enabled { get; }

    /// <summary>The 12 portal roles in the order of <see cref="PortalRoles.All"/>.</summary>
    public IReadOnlyList<RolePolicyRow> Rows => [.. PortalRoles.All.Select(role => rows[role])];

    /// <summary>The roles that may use Tier 3 now: the setting <c>tier3.roles</c> of E02 §6.2 follows from it.</summary>
    public IReadOnlyList<string> Tier3Roles => [.. PortalRoles.All.Where(role => rows[role].MayUse(3))];

    /// <summary>The default row of DR-0233 for a role.</summary>
    /// <exception cref="ArgumentException">Not a portal role.</exception>
    public static RoleGrant DefaultOf(string role) => PortalRoles.IsKnown(role)
        ? new(Tier3Capable.Contains(role, StringComparer.Ordinal) ? [1, 2, 3] : [1, 2], PiiUnmasked: false, CatalogueVisibility.All)
        : throw new ArgumentException("Not a portal role.", nameof(role));

    /// <exception cref="ArgumentException">Not a portal role.</exception>
    public RolePolicyRow For(string role) => Find(role) ?? throw new ArgumentException("Not a portal role.", nameof(role));

    /// <summary>The row of a role; null for anything that is not one of the 12 header values (case-sensitive).</summary>
    public RolePolicyRow? Find(string? role) => role is not null && rows.TryGetValue(role, out var row) ? row : null;

    /// <summary>What masking reads (E15 FR-SEC-005): false for every role the tenant has not unmasked, and for unknown roles.</summary>
    public bool IsPiiUnmasked(string? role) => Find(role)?.PiiUnmasked == true;

    /// <summary>The same overrides with the row of a role replaced, or removed with null.</summary>
    public RolePolicy With(string role, RoleGrant? grant)
    {
        var overrides = new Dictionary<string, RoleGrant>(Overrides, StringComparer.Ordinal);
        if (grant is null)
        {
            overrides.Remove(role);
        }
        else
        {
            overrides[role] = grant;
        }

        return new(overrides, Tier3Enabled);
    }
}

/// <summary>BR-ADM-E14-24: what a tenant may grant a portal role.</summary>
public static partial class RolePolicyRules
{
    public const string UnknownRole = "unknown_role";
    public const string Tier1Required = "tier_1_cannot_be_removed";
    public const string Tier3NotForRole = "tier_3_not_allowed_for_role";
    public const string Tier3Disabled = "tier_3_disabled_for_tenant";
    public const string PiiOnlyAdmin = "pii_unmasked_only_for_admin";
    public const string MaxTags = "at most 50 tags";

    private const int TagLimit = 50;

    /// <summary>The errors of a change of a role; empty when it may be stored.</summary>
    /// <param name="role">Path value, case-sensitive.</param>
    /// <param name="change">The change.</param>
    /// <param name="present">The present policy of the tenant: its Tier 3 switch counts.</param>
    public static IReadOnlyList<FieldError> Check(string role, RolePolicyChange change, RolePolicy present)
    {
        ArgumentNullException.ThrowIfNull(change);
        ArgumentNullException.ThrowIfNull(present);
        if (!PortalRoles.IsKnown(role))
        {
            return [new("role", $"{UnknownRole}: must be one of {string.Join(", ", PortalRoles.All)}")];
        }

        if (change.IsEmpty)
        {
            return [new("body", "give at least one of tiers, piiUnmasked and catalogueVisibility")];
        }

        var errors = new List<FieldError>();
        if (change.Tiers is { } tiers)
        {
            if (tiers.Any(tier => tier is < 1 or > 3) || tiers.Distinct().Count() != tiers.Count)
            {
                errors.Add(new("tiers", "must be distinct values out of 1, 2 and 3"));
            }
            else if (!tiers.Contains(1))
            {
                errors.Add(new("tiers", Tier1Required));
            }
            else if (tiers.Contains(3) && !RolePolicy.Tier3Capable.Contains(role, StringComparer.Ordinal))
            {
                errors.Add(new("tiers", Tier3NotForRole));
            }
            else if (tiers.Contains(3) && !present.Tier3Enabled)
            {
                errors.Add(new("tiers", Tier3Disabled));
            }
        }

        if (change.PiiUnmasked == true && role != "ADMIN")
        {
            errors.Add(new("piiUnmasked", PiiOnlyAdmin));
        }

        if (change.Catalogue is { Tags: { } tags })
        {
            if (tags.Count == 0)
            {
                errors.Add(new("catalogueVisibility", "must be \"all\" or a list of at least one tag"));
            }
            else if (tags.Count > TagLimit)
            {
                errors.Add(new("catalogueVisibility", MaxTags));
            }
            else if (tags.Any(tag => tag is null || !Tag().IsMatch(tag)) || tags.Distinct(StringComparer.Ordinal).Count() != tags.Count)
            {
                errors.Add(new("catalogueVisibility", "tags are distinct, 1-40 characters a-z, A-Z, 0-9, _ or -"));
            }
        }

        return errors;
    }

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9_-]{0,39}$", RegexOptions.CultureInvariant)]
    private static partial Regex Tag();
}

/// <summary>Reads and changes the role policy of a tenant (E14 §3.11 steps 1-4). Every change writes <c>role_policy.changed</c>.</summary>
public interface IRolePolicyAdmin
{
    /// <exception cref="TenantAdminException">Unknown tenant, or the registry cannot be read.</exception>
    Task<RolePolicy> GetPolicyAsync(string identifier, CancellationToken ct);

    /// <summary>Validates against BR-ADM-E14-24 and stores the override; the effective row comes back.</summary>
    /// <exception cref="TenantAdminException">VALIDATION_FAILED with the fields, NOT_FOUND, or the registry or audit cannot be used.</exception>
    Task<RolePolicyRow> SetPolicyAsync(string identifier, string role, RolePolicyChange change, Actor actor, CancellationToken ct);

    /// <summary>Back to the default of one role, or of every role when <paramref name="role"/> is null; the ADMIN allow-list stays.</summary>
    /// <returns>The rows after the reset: one, or all 12.</returns>
    Task<IReadOnlyList<RolePolicyRow>> ResetPolicyAsync(string identifier, string? role, Actor actor, CancellationToken ct);
}

/// <summary>
/// One row as <c>role-policy show</c> and <c>GET …/role-policy</c> give it (E14 §5.2): <c>catalogueVisibility</c> is the
/// text <c>all</c> or a list of tags, and <c>source</c> is <c>default</c> or <c>tenant</c>.
/// </summary>
public sealed record RolePolicyView(string Role, IReadOnlyList<int> Tiers, bool PiiUnmasked, object CatalogueVisibility, string Source)
{
    public static RolePolicyView Of(RolePolicyRow row)
    {
        ArgumentNullException.ThrowIfNull(row);
        return new(row.Role, row.Tiers, row.PiiUnmasked, row.Catalogue.Tags ?? (object)"all", row.Source == RolePolicySource.Tenant ? "tenant" : "default");
    }
}
