using Colorfly.Agent.Catalogue.Loading;
using Colorfly.Agent.Core.Admin;
using Colorfly.Agent.Core.Audit;
using Colorfly.Agent.Core.Catalogues;
using Colorfly.Agent.Core.Runs;
using Colorfly.Agent.Core.Tenancy;
using Microsoft.Extensions.Options;

namespace Colorfly.Agent.Infrastructure.Catalogues;

/// <inheritdoc cref="ICatalogueDraftAdmin"/>
/// <remarks>
/// Only the newest revision of a registry row can be changed, and only while it is a draft. Every change writes
/// <c>catalogue.draft_reviewed</c> in the same transaction as the row (E06 §3.8 postconditions).
/// </remarks>
internal sealed class CatalogueDraftAdmin(DraftStore store, IAuditLog audit, TimeProvider time, IOptions<CatalogueOptions> options) : ICatalogueDraftAdmin
{
    public const int MaxReason = 500;

    public Task<AdminPage<CatalogueDraft>> ListAsync(TenantContext tenant, string? status, int page, int pageSize, CancellationToken ct) => TranslateAsync(async () =>
    {
        ArgumentNullException.ThrowIfNull(tenant);
        if (status is not null && !DraftStatuses.All.Contains(status, StringComparer.Ordinal))
        {
            throw Invalid("status", $"must be one of {string.Join(", ", DraftStatuses.All)}");
        }

        var (items, total) = await store.ListAsync(tenant.TenantId, status, page, pageSize, ct);
        return new AdminPage<CatalogueDraft>(items, page, pageSize, total);
    });

    public Task<CatalogueDraft> GetAsync(TenantContext tenant, Guid draftId, CancellationToken ct) => TranslateAsync(async () =>
    {
        ArgumentNullException.ThrowIfNull(tenant);
        return await store.GetAsync(tenant.TenantId, draftId, ct) ?? throw NotFound();
    });

    public Task<CatalogueDraft> EditAsync(TenantContext tenant, Guid draftId, DraftEdit edit, Actor actor, CancellationToken ct) => TranslateAsync(async () =>
    {
        ArgumentNullException.ThrowIfNull(tenant);
        ArgumentNullException.ThrowIfNull(edit);
        CheckActor(actor);
        return await store.ChangeAsync(tenant.TenantId, draftId, async (before, isLatest) =>
        {
            Changeable(before, isLatest);
            var after = before with { Entry = DraftBuilder.Apply(before.Entry, edit), UpdatedAt = time.GetUtcNow() };
            await AuditAsync(tenant, actor, after, "edited", new() { ["changedFields"] = edit.ChangedFields });
            return (after, after);
        }, ct) ?? throw NotFound();
    });

    public Task<DraftPublication> PublishAsync(TenantContext tenant, Guid draftId, string? reviewer, string? folder, Actor actor, CancellationToken ct) => TranslateAsync(async () =>
    {
        ArgumentNullException.ThrowIfNull(tenant);
        CheckActor(actor);
        return await store.ChangeAsync(tenant.TenantId, draftId, async (before, isLatest) =>
        {
            if (before.Status != DraftStatuses.Excluded)
            {
                Changeable(before, isLatest);
            }

            if (DraftBuilder.ProblemsOf(before, reviewer) is { Count: > 0 } problems)
            {
                throw new TenantAdminException(TenantAdminError.ValidationFailed, "The draft cannot be published; nothing was changed.") { Fields = problems };
            }

            var now = time.GetUtcNow();
            var path = await ExportAsync(before, folder ?? options.Value.DraftExportFolder, ct);
            var after = before with { Status = DraftStatuses.Published, ReviewedBy = reviewer!.Trim(), ReviewedAt = now, ExportPath = path, UpdatedAt = now };
            await AuditAsync(tenant, actor, after, "published", new() { ["reviewer"] = after.ReviewedBy, ["exportPath"] = path });
            return (after, new DraftPublication(after, path));
        }, ct) ?? throw NotFound();
    });

    public Task<CatalogueDraft> RejectAsync(TenantContext tenant, Guid draftId, string? reason, Actor actor, CancellationToken ct) => TranslateAsync(async () =>
    {
        ArgumentNullException.ThrowIfNull(tenant);
        CheckActor(actor);
        return await store.ChangeAsync(tenant.TenantId, draftId, async (before, isLatest) =>
        {
            if (before.Status == DraftStatuses.Excluded)
            {
                throw Invalid("status", $"excluded: the area {before.ExcludedArea} is out of scope in R1 (DR-0226); the draft can be neither published nor rejected");
            }

            Changeable(before, isLatest);
            var text = reason?.Trim() ?? "";
            if (text.Length is 0 or > MaxReason)
            {
                throw Invalid("reason", $"is required, at most {MaxReason} characters");
            }

            var now = time.GetUtcNow();
            var after = before with { Status = DraftStatuses.Rejected, ReviewedBy = actor.Name, ReviewedAt = now, Reason = text, UpdatedAt = now };
            await AuditAsync(tenant, actor, after, "rejected", []);
            return (after, after);
        }, ct) ?? throw NotFound();
    });

    /// <summary>Writes <c>&lt;id&gt;.yaml</c>, or <c>&lt;id&gt;.r&lt;revision&gt;.yaml</c> when that file is there already.</summary>
    private static async Task<string> ExportAsync(CatalogueDraft draft, string folder, CancellationToken ct)
    {
        try
        {
            var target = Path.GetFullPath(folder);
            Directory.CreateDirectory(target);
            var path = Path.Combine(target, $"{draft.Entry.Id}.yaml");
            if (File.Exists(path))
            {
                path = Path.Combine(target, $"{draft.Entry.Id}.r{draft.Revision}.{draft.DraftId.ToString("N")[..8]}.yaml");
            }

            var header = $"# Exported from the dynamic-report draft {draft.DraftId} (revision {draft.Revision}) of {draft.TableName} for a catalogue PR (FR-CAT-013).\n"
                + $"# Active only after the PR merges, a DBA reviews {draft.Entry.BackingObject} and the catalogue version is published.\n";
            await File.WriteAllTextAsync(path, header + YamlJson.Write(DraftBuilder.Export(draft.Entry, draft)), ct);
            return path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw Invalid("out", "the folder cannot be written");
        }
    }

    private static void Changeable(CatalogueDraft draft, bool isLatest)
    {
        if (draft.Status != DraftStatuses.Draft)
        {
            throw new TenantAdminException(TenantAdminError.Conflict, $"The draft is {draft.Status}; nothing was changed.");
        }

        if (!isLatest)
        {
            throw new TenantAdminException(TenantAdminError.Conflict, "A newer revision of this registry row exists; review that one.");
        }
    }

    /// <summary>Event <c>catalogue.draft_reviewed</c> (E06 §3.8 postconditions): actor, tenant and draft id.</summary>
    private Task<string> AuditAsync(TenantContext tenant, Actor actor, CatalogueDraft draft, string action, Dictionary<string, object?> payload)
    {
        payload["actorType"] = actor.Type switch { ActorType.Cli => "cli", ActorType.AdminApi => "adminApi", _ => "system" };
        payload["osUser"] = actor.OsUser;
        payload["identifier"] = tenant.Identifier;
        payload["draftId"] = draft.DraftId;
        payload["entryId"] = draft.Entry.Id;
        payload["revision"] = draft.Revision;
        payload["action"] = action;
        payload["status"] = draft.Status;
        return audit.WriteEventAsync(
            new("catalogue.draft_reviewed", actor.Name, AuditOutcome.Succeeded) { TenantId = tenant.TenantId, Payload = payload }, CancellationToken.None);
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
        catch (FormatException ex)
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

    private static TenantAdminException NotFound() => new(TenantAdminError.NotFound, "The tenant has no draft with this id.");

    private static TenantAdminException Invalid(string field, string message) =>
        new(TenantAdminError.ValidationFailed, "Nothing was changed.") { Fields = [new(field, message)] };
}
