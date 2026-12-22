using Colorfly.Agent.Core.Runs;

namespace Colorfly.Agent.Core.Privacy;

/// <summary>A value of a personal-data column and its kind.</summary>
public sealed record PiiValue(PiiKind Kind, string Value);

/// <summary>A token of the map of a thread and the value it stands for.</summary>
public sealed record PiiToken(string Token, PiiKind Kind, string Value);

/// <summary>
/// Personal data for the model (E15 FR-SEC-004, UC-SEC-04 steps 4-8): each value gets a token that is the same for the
/// whole thread, and only this map turns tokens back into values. A token of another thread or tenant never resolves.
/// </summary>
public interface IPiiTokenizer
{
    /// <summary>The tokens of the values, in their order; new values get the next numbers of the thread.</summary>
    /// <exception cref="RunStoreException">The map cannot be stored: nothing un-tokenised may go to the model (E15 §3.4 E1).</exception>
    Task<IReadOnlyList<string>> TokeniseAsync(TenantUserContext caller, string threadId, IReadOnlyList<PiiValue> values, CancellationToken ct);

    /// <summary>
    /// Text of the model for display (step 8): each token becomes its value, masked unless <paramref name="unmasked"/>;
    /// a token that is not in the map of the thread becomes <see cref="PiiMasker.Masked"/>. Never throws for the map: when
    /// it cannot be read, every token is masked.
    /// </summary>
    Task<string> DetokeniseAsync(TenantUserContext caller, string threadId, string text, bool unmasked, CancellationToken ct);

    /// <summary>The value of a token of the thread, for a filter (step 7); null when the thread has no such token.</summary>
    /// <exception cref="RunStoreException">The map cannot be read.</exception>
    Task<string?> ResolveAsync(TenantUserContext caller, string threadId, string token, CancellationToken ct);
}

/// <summary>Where the token maps of the threads are kept: encrypted, by tenant and thread (E15 §6.1 <c>app.pii_token_map</c>).</summary>
public interface IPiiTokenStore
{
    /// <summary>The tokens of the values, in their order, adding those that are new with the next numbers of the thread.</summary>
    /// <param name="tenantId">Tenant of the thread.</param>
    /// <param name="threadId">The thread.</param>
    /// <param name="values">Different values.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <exception cref="RunStoreException">The map cannot be read or stored.</exception>
    Task<IReadOnlyList<PiiToken>> GetOrAddAsync(Guid tenantId, string threadId, IReadOnlyList<PiiValue> values, CancellationToken ct);

    /// <summary>Those of the tokens that the thread has.</summary>
    /// <exception cref="RunStoreException">The map cannot be read.</exception>
    Task<IReadOnlyList<PiiToken>> FindAsync(Guid tenantId, string threadId, IReadOnlyCollection<string> tokens, CancellationToken ct);
}

/// <summary>The tokenizer over a store of maps.</summary>
public sealed class PiiTokenizer(IPiiTokenStore store) : IPiiTokenizer
{
    public async Task<IReadOnlyList<string>> TokeniseAsync(TenantUserContext caller, string threadId, IReadOnlyList<PiiValue> values, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentException.ThrowIfNullOrEmpty(threadId);
        ArgumentNullException.ThrowIfNull(values);
        if (values.Count == 0)
        {
            return [];
        }

        // One token per value, whatever column it comes from (unique value_hash per thread, E15 §6.1).
        var distinct = values.DistinctBy(value => value.Value, StringComparer.Ordinal).ToList();
        var tokens = await store.GetOrAddAsync(caller.TenantId, threadId, distinct, ct);
        var byValue = tokens.ToDictionary(token => token.Value, token => token.Token, StringComparer.Ordinal);
        return [.. values.Select(value => byValue[value.Value])];
    }

    public async Task<string> DetokeniseAsync(TenantUserContext caller, string threadId, string text, bool unmasked, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(text);
        if (!PiiTokens.HasAny(text))
        {
            return text;
        }

        var wanted = PiiTokens.Find(text);
        IReadOnlyList<PiiToken> found = [];
        if (wanted.Count > 0 && !string.IsNullOrEmpty(threadId))
        {
            try
            {
                found = await store.FindAsync(caller.TenantId, threadId, wanted, ct);
            }
            catch (RunStoreException)
            {
                // Masked is always safe to show.
            }
        }

        var values = found.ToDictionary(token => token.Token, StringComparer.Ordinal);
        return PiiTokens.Replace(text, token => values.TryGetValue(token, out var value)
            ? (unmasked ? value.Value : PiiMasker.MaskValue(value.Kind, value.Value) ?? PiiMasker.Masked)
            : PiiMasker.Masked);
    }

    public async Task<string?> ResolveAsync(TenantUserContext caller, string threadId, string token, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(caller);
        if (string.IsNullOrEmpty(threadId) || PiiTokens.Normalise(token) is not { } normal)
        {
            return null;
        }

        var found = await store.FindAsync(caller.TenantId, threadId, [normal], ct);
        return found.Count == 1 ? found[0].Value : null;
    }
}
