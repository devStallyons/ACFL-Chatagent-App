namespace Colorfly.Agent.Infrastructure.Privacy;

/// <summary>
/// What readers of the audit trail show in the place of a user id (BR-SEC-E15-14). The audit tables are append-only
/// ledger tables (BR-AUD-E13-05): no login can replace the id of an erased user in them, so every reader asks here.
/// </summary>
internal sealed class ErasedUsers(ErasureStore store, UserPseudonyms pseudonyms)
{
    /// <summary>
    /// A function from the user id and time of an audit row of the tenant to the id to show: the pseudonym for a row of an
    /// erased user from before the erasure, else the id itself.
    /// </summary>
    /// <exception cref="Core.Runs.RunStoreException">
    /// The register cannot be read, or users were erased but the erasure key is not set: then no id can be shown safely.
    /// </exception>
    public async Task<Func<string, DateTimeOffset, string>> ShownAsAsync(Guid tenantId, CancellationToken ct)
    {
        var erased = await store.ErasedAsync(tenantId, ct);
        if (erased.Count == 0)
        {
            return (user, _) => user;
        }

        if (!pseudonyms.IsConfigured)
        {
            throw new Core.Runs.RunStoreException("Users of the tenant were erased, but Colorfly:Privacy:ErasureKey is not set: the audit trail cannot be shown.");
        }

        return (user, at) => erased.TryGetValue(pseudonyms.Of(tenantId, user), out var erasedAt) && at < erasedAt ? pseudonyms.Of(tenantId, user) : user;
    }
}
