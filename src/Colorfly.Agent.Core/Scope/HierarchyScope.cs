using Colorfly.Agent.Core.Tenancy;

namespace Colorfly.Agent.Core.Scope;

/// <summary>
/// The rows a user may see (FR-SEC-013). Only <see cref="IScopeResolver"/> makes one, from <c>ai.user_scope</c>; no text of
/// the user or the model can change it. Never write the code lists to a log or the audit trail: use their number.
/// </summary>
public sealed record HierarchyScope
{
    /// <summary>All rows, also dealers without a mapping. Only for <c>ADMIN</c> codes on the tenant's allow-list.</summary>
    public required bool All { get; init; }

    public required string Role { get; init; }

    public required string UserCode { get; init; }

    /// <summary>For the interpretation line, at most 80 characters, for example <c>ASM area of ASM-T01</c>.</summary>
    public required string Node { get; init; }

    /// <summary>
    /// The dealers are every dealer of the mapping of the distributor, as for the one SH of a small one. A question about the
    /// whole company then needs no remark that the figures are those of an area.
    /// </summary>
    public bool AllMappedDealers { get; init; }

    /// <summary>Hash of role, user code and codes (BR-SEC-E15-23).</summary>
    public required string Fingerprint { get; init; }

    public IReadOnlyList<string> DealerCodes { get; init; } = [];

    /// <summary>The own accounts of an MDD or SMD; empty for every other role.</summary>
    public IReadOnlyList<string> MddCodes { get; init; } = [];

    /// <summary>Dealers for accessory datasets (BR-SEC-E15-18).</summary>
    public IReadOnlyList<string> AccessoryDealerCodes { get; init; } = [];

    /// <summary>The codes a column is filtered with. An empty list means no rows, never all rows.</summary>
    /// <exception cref="InvalidOperationException">The scope is <see cref="All"/>: the query must have no scope filter.</exception>
    public IReadOnlyList<string> CodesFor(ScopeKey key) => All
        ? throw new InvalidOperationException("A scope of all rows has no codes.")
        : key switch
        {
            ScopeKey.Dealer => DealerCodes,
            ScopeKey.AccessoryDealer => AccessoryDealerCodes,
            ScopeKey.Mdd => MddCodes,
            _ => throw new ArgumentOutOfRangeException(nameof(key), key, null),
        };
}

/// <summary>What the codes in a scope column stand for.</summary>
public enum ScopeKey
{
    Dealer,
    AccessoryDealer,
    Mdd,
}

public interface IScopeResolver
{
    /// <param name="tenant">The tenant.</param>
    /// <param name="userCode">USER_CODE, or the DealerCode for role <c>DEALER</c>.</param>
    /// <param name="role">The role the app claims. It has to agree with the database (BR-SEC-E15-19).</param>
    /// <param name="bypassCache">True for scheduled runs.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <exception cref="TenantDbUnavailableException">The tenant database cannot be read.</exception>
    Task<ScopeResult> ResolveAsync(TenantContext tenant, string userCode, string role, bool bypassCache, CancellationToken ct);

    /// <summary>
    /// Starts reading the scope into the cache when it is not there, as when the user opens the chat, so that the first
    /// question does not wait for a slow <c>ai.user_scope</c>. Returns at once and never fails; a question asked while the
    /// read runs waits for that read.
    /// </summary>
    void Prepare(TenantContext tenant, string userCode, string role)
    {
    }
}

/// <summary>Either the scope or the reason why there is none.</summary>
public sealed record ScopeResult
{
    private ScopeResult()
    {
    }

    public HierarchyScope? Scope { get; private init; }

    /// <summary>For the audit trail: <c>no_row</c>, <c>role_mismatch</c>, <c>empty</c> or <c>admin_not_allowed</c>.</summary>
    public string? Reason { get; private init; }

    public static ScopeResult Resolved(HierarchyScope scope) => new() { Scope = scope };

    public static ScopeResult Unresolved(string reason) => new() { Reason = reason };
}
