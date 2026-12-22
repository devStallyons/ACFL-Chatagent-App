using Colorfly.Agent.Catalogue;
using Colorfly.Agent.Core.Audit;
using Colorfly.Agent.Core.Catalogues;
using Colorfly.Agent.Core.Runs;
using Colorfly.Agent.Core.Tenancy;

namespace Colorfly.Agent.Infrastructure.Catalogues;

/// <inheritdoc cref="ICatalogueOverrideAdmin"/>
/// <remarks>The entry must exist in the catalogue in use: the Active version, or the files when none is published.</remarks>
internal sealed class CatalogueOverrideAdmin(
    CatalogueOverrideStore store, CatalogueOverrides cache, CatalogueSource catalogue, IAuditLog audit, TimeProvider time) : ICatalogueOverrideAdmin
{
    public const string UnknownEntry = "is no report, metric or dimension of the catalogue in use";

    public Task<IReadOnlyList<CatalogueOverride>> ListAsync(TenantContext tenant, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(tenant);
        return TranslateAsync(() => store.ReadAllAsync(tenant.TenantId, ct));
    }

    public Task<CatalogueOverride> SetAsync(TenantContext tenant, string entryId, CatalogueOverrideChange change, Actor actor, CancellationToken ct) => TranslateAsync(async () =>
    {
        ArgumentNullException.ThrowIfNull(tenant);
        ArgumentNullException.ThrowIfNull(change);
        CheckActor(actor);
        var kind = (await CurrentAsync(ct)).KindOf(entryId ?? "") ?? throw Invalid("entryId", UnknownEntry);
        if (change.SetsValueSynonyms && change.ValueSynonyms is { Count: > 0 } && kind != "dimension")
        {
            throw Invalid("valueSynonyms", "only a dimension has values");
        }

        var result = await store.ChangeAsync(
            tenant.TenantId,
            entryId!,
            async before =>
            {
                var after = new CatalogueOverride(
                    entryId!,
                    kind,
                    change.SetsEnabled ? change.Enabled : before?.Enabled,
                    change.SetsSynonyms ? (change.Synonyms is { IsEmpty: false } synonyms ? synonyms : null) : before?.Synonyms,
                    change.SetsValueSynonyms ? (change.ValueSynonyms is { Count: > 0 } values ? values : null) : before?.ValueSynonyms,
                    actor.Name,
                    time.GetUtcNow());
                var empty = after.Enabled is null && after.Synonyms is null && after.ValueSynonyms is null;
                await AuditAsync(tenant, actor, entryId!, kind, before, empty ? null : after, change);
                return (empty ? null : after, after);
            },
            ct);
        cache.Forget(tenant.TenantId);
        return result;
    });

    public Task DeleteAsync(TenantContext tenant, string entryId, Actor actor, CancellationToken ct) => TranslateAsync(async () =>
    {
        ArgumentNullException.ThrowIfNull(tenant);
        CheckActor(actor);
        await store.ChangeAsync<bool>(
            tenant.TenantId,
            entryId ?? "",
            async before =>
            {
                if (before is null)
                {
                    throw new TenantAdminException(TenantAdminError.NotFound, "The tenant has no override for this entry.");
                }

                await AuditAsync(tenant, actor, before.EntryId, before.EntryKind, before, null, null);
                return (null, true);
            },
            ct);
        cache.Forget(tenant.TenantId);
        return true;
    });

    private async Task<CatalogueSnapshot> CurrentAsync(CancellationToken ct)
    {
        try
        {
            return await catalogue.RefreshAsync(ct);
        }
        catch (RunStoreException)
        {
            return catalogue.Current;
        }
    }

    /// <summary>Event <c>catalogue.override.changed</c> (E14 §8.3): the names of the changed fields and the old and new switch.</summary>
    private Task<string> AuditAsync(
        TenantContext tenant, Actor actor, string entryId, string kind, CatalogueOverride? before, CatalogueOverride? after, CatalogueOverrideChange? change)
    {
        var changed = change is null
            ? ["enabled", "synonyms", "valueSynonyms"]
            : new[] { (change.SetsEnabled, "enabled"), (change.SetsSynonyms, "synonyms"), (change.SetsValueSynonyms, "valueSynonyms") }.Where(field => field.Item1).Select(field => field.Item2).ToArray();
        return audit.WriteEventAsync(
            new("catalogue.override.changed", actor.Name, AuditOutcome.Succeeded)
            {
                TenantId = tenant.TenantId,
                Payload = new Dictionary<string, object?>
                {
                    ["actorType"] = actor.Type switch { ActorType.Cli => "cli", ActorType.AdminApi => "adminApi", _ => "system" },
                    ["osUser"] = actor.OsUser,
                    ["identifier"] = tenant.Identifier,
                    ["entryId"] = entryId,
                    ["entryKind"] = kind,
                    ["action"] = after is null ? "deleted" : before is null ? "created" : "updated",
                    ["changedFields"] = changed,
                    ["enabledBefore"] = before?.Enabled,
                    ["enabledAfter"] = after?.Enabled,
                    ["synonyms"] = after?.Synonyms,
                    ["valueSynonyms"] = after?.ValueSynonyms,
                },
            },
            CancellationToken.None); // not cancelled: the event would stay without its change
    }

    private static async Task<T> TranslateAsync<T>(Func<Task<T>> action)
    {
        try
        {
            return await action();
        }
        catch (AuditWriteException ex)
        {
            throw new TenantAdminException(TenantAdminError.AuditUnavailable, ex.Message);
        }
        catch (RunStoreException ex)
        {
            throw new TenantAdminException(TenantAdminError.RegistryUnavailable, ex.Message);
        }
    }

    private static void CheckActor(Actor actor)
    {
        var rules = new TenantRules();
        rules.Actor(actor);
        rules.ThrowIfInvalid();
    }

    private static TenantAdminException Invalid(string field, string message) =>
        new(TenantAdminError.ValidationFailed, "Nothing was changed.") { Fields = [new(field, message)] };
}
