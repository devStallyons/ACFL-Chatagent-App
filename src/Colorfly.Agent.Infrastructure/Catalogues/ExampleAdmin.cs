using System.Globalization;
using Colorfly.Agent.Catalogue.Loading;
using Colorfly.Agent.Core.Admin;
using Colorfly.Agent.Core.Audit;
using Colorfly.Agent.Core.Catalogues;
using Colorfly.Agent.Core.Runs;
using Colorfly.Agent.Core.Tenancy;

namespace Colorfly.Agent.Infrastructure.Catalogues;

/// <inheritdoc cref="IExampleAdmin"/>
/// <remarks>Also what a publish does to the store (E06 §3.7 step 1, §8 example re-validation, E14 §8.3 promotion-apply-check).</remarks>
internal sealed class ExampleAdmin(
    ExampleRepository repository, ExampleStore store, ExampleChecker checker, CatalogueSource source, IAuditLog audit, TimeProvider time) : IExampleAdmin
{
    public Task<AdminPage<ApprovedExample>> ListAsync(string? status, int page, int pageSize, CancellationToken ct) => TranslateAsync(() =>
    {
        if (status is not (null or ApprovedExample.Active or ApprovedExample.Retired))
        {
            throw Invalid("status", "must be active or retired");
        }

        return repository.ListAsync(status, page, pageSize, ct);
    });

    public Task<ApprovedExample> AddAsync(ExampleInput input, TenantContext? validateTenant, Actor actor, CancellationToken ct) => TranslateAsync(async () =>
    {
        ArgumentNullException.ThrowIfNull(input);
        CheckActor(actor);
        var fields = Check(input);
        if (fields.Count > 0)
        {
            throw new TenantAdminException(TenantAdminError.ValidationFailed, "The example was not stored.") { Fields = fields };
        }

        var sql = input.Sql.Trim();
        var guard = checker.GuardFor(await ViewsFolderAsync(ct));
        var (accepted, reason) = ExampleChecker.Guard(guard, sql);
        if (accepted is not null && validateTenant is not null)
        {
            reason = await checker.DescribeAsync(validateTenant, accepted, ct);
        }

        if (reason is not null)
        {
            throw Invalid("sql", reason);
        }

        var stored = await repository.InsertAsync(
            new ExampleWrite(null, input.Question.Trim(), input.Language, sql, [.. input.Tags.Select(tag => tag.Trim())], accepted!.Views, "review"), actor.Name, time.GetUtcNow(), ct);
        await AuditAsync("catalogue.example_added", actor, new() { ["exampleId"] = stored.ExampleId, ["storeVersion"] = stored.StoreVersion, ["validateTenant"] = validateTenant?.Identifier });
        await RefreshAsync(ct);
        return stored;
    });

    public Task<ApprovedExample> SetStatusAsync(Guid exampleId, string status, Actor actor, CancellationToken ct) => TranslateAsync(async () =>
    {
        CheckActor(actor);
        if (status is not (ApprovedExample.Active or ApprovedExample.Retired))
        {
            throw Invalid("status", "must be active or retired");
        }

        var example = await repository.ReadAsync(exampleId, ct) ?? throw NotFound();
        if (status == ApprovedExample.Active && example.Status != status
            && ExampleChecker.Guard(checker.GuardFor(await ViewsFolderAsync(ct)), example.Sql).Reason is { } reason)
        {
            throw Invalid("status", $"the SQL of the example is not accepted any more: {reason}");
        }

        var changed = await repository.SetStatusAsync(exampleId, status, status == ApprovedExample.Retired ? $"retired by {actor.Name}" : null, time.GetUtcNow(), ct)
            ?? throw NotFound();
        if (example.Status != status)
        {
            await AuditAsync(
                status == ApprovedExample.Retired ? "catalogue.example_retired" : "catalogue.example_activated",
                actor,
                new() { ["exampleId"] = exampleId, ["key"] = example.Key, ["reason"] = status == ApprovedExample.Retired ? "admin" : null, ["storeVersion"] = changed.StoreVersion });
            await RefreshAsync(ct);
        }

        return changed;
    });

    /// <summary>
    /// After a version became Active: stores the examples of its <c>examples/*.yaml</c> that pass the guard (and the describe
    /// check on <paramref name="tenant"/>), checks the other active examples again and retires those that fail, with the audit
    /// event <c>catalogue.example_retired</c>, and marks the promotions of the bundle Applied.
    /// </summary>
    public async Task<ExampleSyncReport> SyncAsync(string folder, string catalogueVersion, TenantContext? tenant, Actor actor, CancellationToken ct)
    {
        var (entries, _) = ExampleFiles.Read(folder); // their format was checked before the version was stored
        var guard = checker.GuardFor(folder);
        var rejected = new List<ExampleProblem>();
        var writes = new List<ExampleWrite>();
        foreach (var entry in entries)
        {
            var (accepted, reason) = ExampleChecker.Guard(guard, entry.Sql);
            if (accepted is not null && tenant is not null)
            {
                reason = await checker.DescribeAsync(tenant, accepted, ct);
            }

            if (reason is not null)
            {
                rejected.Add(new(entry.Key, reason));
                continue;
            }

            writes.Add(new ExampleWrite(entry.Key, entry.Question, entry.Language, entry.Sql, entry.Tags, accepted!.Views, entry.PromotionId is null ? "seed" : "review")
            {
                PromotionId = entry.PromotionId,
            });
        }

        var keys = writes.Select(write => write.Key).ToHashSet(StringComparer.Ordinal);
        var retire = new List<(ApprovedExample Example, string Reason)>();
        foreach (var example in (await repository.ReadActiveAsync(ct)).Where(example => example.Key is null || !keys.Contains(example.Key)))
        {
            var (accepted, reason) = ExampleChecker.Guard(guard, example.Sql);
            if (accepted is not null && tenant is not null)
            {
                reason = await checker.DescribeAsync(tenant, accepted, ct);
            }

            if (reason is not null)
            {
                retire.Add((example, reason));
            }
        }

        var promotions = writes.Select(write => write.PromotionId).OfType<Guid>().ToList();
        var (version, added, applied) = await repository.SyncAsync(
            writes, [.. retire.Select(item => (item.Example.ExampleId, item.Reason))], promotions, catalogueVersion, actor.Name, time.GetUtcNow(), ct);
        foreach (var problem in rejected)
        {
            await AuditAsync("catalogue.example_rejected", actor, new() { ["key"] = problem.Example, ["reason"] = problem.Reason, ["catalogueVersion"] = catalogueVersion });
        }

        foreach (var (example, reason) in retire)
        {
            await AuditAsync(
                "catalogue.example_retired",
                actor,
                new() { ["exampleId"] = example.ExampleId, ["key"] = example.Key, ["reason"] = reason, ["catalogueVersion"] = catalogueVersion, ["validateTenant"] = tenant?.Identifier });
        }

        if (applied.Count > 0)
        {
            await AuditAsync("promotion.applied", actor, new() { ["promotionIds"] = applied, ["catalogueVersion"] = catalogueVersion });
        }

        await RefreshAsync(ct);
        return new(version, store.Count, added, rejected, [.. retire.Select(item => new ExampleProblem(item.Example.Key ?? item.Example.ExampleId.ToString(), item.Reason))], applied);
    }

    /// <summary>The catalogue that this process uses: its views decide what the guard accepts.</summary>
    internal async Task<string> ViewsFolderAsync(CancellationToken ct) =>
        source.Version is { } version && await source.FolderOfAsync(version, ct) is { } folder ? folder : source.Files.Folder;

    internal static List<FieldError> Check(ExampleInput input)
    {
        var fields = new List<FieldError>();
        if (string.IsNullOrWhiteSpace(input.Question) || input.Question.Trim().Length > ExampleFiles.MaxQuestion)
        {
            fields.Add(new("question", string.Create(CultureInfo.InvariantCulture, $"is required, at most {ExampleFiles.MaxQuestion} characters")));
        }

        if (!ExampleFiles.Languages.Contains(input.Language ?? "", StringComparer.Ordinal))
        {
            fields.Add(new("language", $"must be one of {string.Join(", ", ExampleFiles.Languages)}"));
        }

        if (string.IsNullOrWhiteSpace(input.Sql) || input.Sql.Length > ExampleFiles.MaxSql)
        {
            fields.Add(new("sql", string.Create(CultureInfo.InvariantCulture, $"is required, at most {ExampleFiles.MaxSql} characters")));
        }

        if (input.Tags is null || input.Tags.Count > ExampleFiles.MaxTags || input.Tags.Any(tag => string.IsNullOrWhiteSpace(tag) || tag.Trim().Length > ExampleFiles.MaxTag))
        {
            fields.Add(new("tags", string.Create(CultureInfo.InvariantCulture, $"at most {ExampleFiles.MaxTags} tags of 1-{ExampleFiles.MaxTag} characters")));
        }

        return fields;
    }

    private async Task RefreshAsync(CancellationToken ct)
    {
        try
        {
            await store.RefreshAsync(ct);
        }
        catch (RunStoreException)
        {
            // The catalogue poll tries again.
        }
    }

    private async Task AuditAsync(string type, Actor actor, Dictionary<string, object?> payload)
    {
        payload["actorType"] = actor.Type switch { ActorType.Cli => "cli", ActorType.AdminApi => "adminApi", _ => "system" };
        payload["osUser"] = actor.OsUser;
        await audit.WriteEventAsync(new(type, actor.Name, AuditOutcome.Succeeded) { Payload = payload }, CancellationToken.None);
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

    private static TenantAdminException NotFound() => new(TenantAdminError.NotFound, "There is no example with this id.");
}
