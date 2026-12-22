using System.Security.Cryptography;
using Colorfly.Agent.Catalogue;
using Colorfly.Agent.Catalogue.Bundles;
using Colorfly.Agent.Catalogue.Loading;
using Colorfly.Agent.Core.Audit;
using Colorfly.Agent.Core.Catalogues;
using Colorfly.Agent.Core.Runs;
using Colorfly.Agent.Core.Tenancy;
using Microsoft.Extensions.Options;

namespace Colorfly.Agent.Infrastructure.Catalogues;

/// <inheritdoc cref="ICatalogueAdmin"/>
internal sealed class CatalogueAdmin(
    CatalogueVersionStore store,
    CatalogueSource source,
    CatalogueValidator validator,
    IAuditLog audit,
    TimeProvider time,
    IOptions<CatalogueOptions> options,
    ExampleAdmin? examples = null)
    : ICatalogueAdmin
{
    private const int MaxPageSize = 200;

    private static readonly string[] EntryFolders = ["reports", "metrics", "dimensions", "time"];

    public Task<CataloguePublishResult> PublishAsync(Stream bundle, CataloguePublishOptions publish, Actor actor, CancellationToken ct) =>
        TranslateAsync(() => PublishCoreAsync(bundle, publish, actor, ct));

    private async Task<CataloguePublishResult> PublishCoreAsync(Stream bundle, CataloguePublishOptions publish, Actor actor, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(bundle);
        ArgumentNullException.ThrowIfNull(publish);
        CheckActor(actor);
        var bytes = await ReadAsync(bundle, options.Value.MaxBundleBytes, ct);
        var sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
        if (bytes.Length > options.Value.MaxBundleBytes)
        {
            throw await RejectAsync(null, sha256, actor, publish, [new FieldError("bundle", $"{CatalogueBundleException.TooLarge}: a bundle has at most {options.Value.MaxBundleBytes} bytes")], ct);
        }

        OpenedBundle opened;
        try
        {
            opened = CatalogueBundle.Open(bytes);
        }
        catch (CatalogueBundleException ex)
        {
            throw await RejectAsync(null, sha256, actor, publish, [new FieldError(ex.Field, ex.Message)], ct);
        }

        var folder = Path.Combine(options.Value.BundleFolder, "check-" + Guid.NewGuid().ToString("N"));
        try
        {
            opened.ExtractTo(folder);

            // Steps 4 and 5 of E14 §3.3: the files themselves, then the database of the tenant.
            var load = CatalogueValidator.Load(folder, source.AcceptPlaceholders, opened.Version);
            var errors = load.Findings.Where(finding => finding.Level == FindingLevel.Error).Select(finding => FieldOf(folder, finding)).ToList();
            if (load.Snapshot is { } loaded && loaded.Semver != opened.Manifest.Version)
            {
                errors.Add(new("manifest.version", $"is {opened.Manifest.Version}, but catalogue.yaml has {loaded.Semver}"));
            }

            // The format of examples/*.yaml (FR-CAT-011); their SQL is checked when the version becomes Active.
            errors.AddRange(ExampleFiles.Read(folder).Errors.Select(error => new FieldError(error.Field, error.Message)));

            if (errors.Count > 0 || load.Snapshot is not { } snapshot)
            {
                throw await RejectAsync(opened.Version, sha256, actor, publish, [.. errors], ct);
            }

            CatalogueValidation? validation = null;
            if (publish.ValidateTenant is { } tenant)
            {
                try
                {
                    validation = ValidationOf(tenant, await validator.LoadAsync(folder, source.AcceptPlaceholders, tenant, actor, ct, opened.Version));
                }
                catch (TenantDbUnavailableException)
                {
                    await LogAsync(opened.Version, sha256, "rejected", [$"{TenantDbUnavailableException.ErrorCode}: the tenant {tenant.Identifier} could not be checked"], actor, ct);
                    await AuditPublishedAsync(actor, AuditOutcome.Failed, opened.Version, null, publish, null, ct);
                    throw;
                }
            }

            var activate = !publish.DryRun && (validation is null || validation.Passed || publish.Force);
            var counts = snapshot.Counts;
            var info = new CatalogueVersionInfo(
                opened.Version,
                opened.Manifest.Version,
                opened.Manifest.GitSha,
                CatalogueVersionStore.Validated,
                sha256,
                new(counts.Reports, counts.Metrics, counts.Dimensions),
                validation,
                actor.Name,
                time.GetUtcNow(),
                null);
            var stored = await store.InsertAsync(info, bytes, activate, ct);
            string? previous = null;
            if (!stored && activate && (await store.ReadAsync(opened.Version, ct))?.Status != CatalogueVersionStore.Active)
            {
                previous = await store.ActivateAsync(opened.Version, actor.Name, time.GetUtcNow(), ct);
            }

            var status = activate ? CatalogueVersionStore.Active : (await store.ReadAsync(opened.Version, ct))?.Status ?? CatalogueVersionStore.Validated;
            await LogAsync(opened.Version, sha256, activate ? "active" : "validated", [], actor, ct);
            await AuditPublishedAsync(actor, AuditOutcome.Succeeded, opened.Version, status, publish, validation, ct);
            ExampleSyncReport? synced = null;
            if (activate)
            {
                await AuditActivatedAsync(actor, opened.Version, previous, ct);
                await RefreshAsync(ct);
                synced = await SyncExamplesAsync(folder, opened.Version, publish.ValidateTenant, actor, ct);
            }

            return new(
                opened.Version,
                opened.Manifest.Version,
                opened.Manifest.GitSha,
                status,
                info.Entries,
                validation,
                [.. load.Findings.Where(finding => finding.Level == FindingLevel.Warning).Select(finding => finding.ToString())],
                AlreadyStored: !stored)
            {
                Examples = synced,
            };
        }
        finally
        {
            TryDelete(folder);
        }
    }

    /// <summary>
    /// The example store after a version became Active (E06 §3.7, §8). When the tenant cannot be reached now, the examples
    /// are checked with the guard alone: the version is Active already.
    /// </summary>
    private async Task<ExampleSyncReport?> SyncExamplesAsync(string folder, string version, TenantContext? tenant, Actor actor, CancellationToken ct)
    {
        if (examples is null)
        {
            return null;
        }

        try
        {
            return await examples.SyncAsync(folder, version, tenant, actor, ct);
        }
        catch (TenantDbUnavailableException) when (tenant is not null)
        {
            return await examples.SyncAsync(folder, version, null, actor, ct);
        }
    }

    public Task<CataloguePage<CatalogueVersionInfo>> ListVersionsAsync(int page, int pageSize, CancellationToken ct)
    {
        CheckPage(page, pageSize);
        return TranslateAsync(() => store.ListAsync(page, pageSize, ct));
    }

    public Task<CataloguePage<CataloguePublication>> ListPublicationsAsync(int page, int pageSize, CancellationToken ct)
    {
        CheckPage(page, pageSize);
        return TranslateAsync(() => store.ListPublicationsAsync(page, pageSize, ct));
    }

    public Task<ActiveCatalogue> GetActiveAsync(CancellationToken ct) => TranslateAsync(async () =>
    {
        var loaded = source.Current;
        if (await store.ReadActiveAsync(ct) is { } active && await source.LoadAsync(active.Version, ct) is { } snapshot)
        {
            return new ActiveCatalogue(active.Version, "published", active.PublishedAt, snapshot.EntryIds, loaded.Version, source.LoadedAt);
        }

        var files = source.Files.Current;
        return new ActiveCatalogue(files.Version, "files", null, files.EntryIds, loaded.Version, source.LoadedAt);
    });

    public Task<CatalogueVersionInfo> ActivateAsync(string version, Actor actor, CancellationToken ct) => TranslateAsync(async () =>
    {
        CheckActor(actor);
        string? previous;
        try
        {
            previous = await store.ActivateAsync(version ?? "", actor.Name, time.GetUtcNow(), ct);
        }
        catch (KeyNotFoundException)
        {
            throw new TenantAdminException(TenantAdminError.NotFound, "There is no catalogue version with this name; see catalogue list.");
        }

        await AuditActivatedAsync(actor, version!, previous, ct);
        await RefreshAsync(ct);
        return (await store.ReadAsync(version!, ct))!;
    });

    public Task<CatalogueValidation> ValidateAsync(TenantContext tenant, string? version, Actor actor, CancellationToken ct) => TranslateAsync(async () =>
    {
        ArgumentNullException.ThrowIfNull(tenant);
        version ??= (await store.ReadActiveAsync(ct))?.Version;
        var folder = version is null
            ? source.Files.Folder
            : await source.FolderOfAsync(version, ct) ?? throw new TenantAdminException(TenantAdminError.NotFound, "There is no catalogue version with this name; see catalogue list.");
        return ValidationOf(tenant, await validator.LoadAsync(folder, source.AcceptPlaceholders, tenant, actor, ct, version));
    });

    /// <summary>Findings of the tenant check as issues per entry, object and column (E14 §3.3 5a, AC-E14-05).</summary>
    internal static CatalogueValidation ValidationOf(TenantContext tenant, CatalogueLoadResult result) => new(
        tenant.Identifier,
        result.Snapshot is not null,
        [.. result.Findings.Select(finding =>
        {
            var isObject = finding.Entry.StartsWith("ai.", StringComparison.OrdinalIgnoreCase);
            return new CatalogueIssue(
                isObject ? null : finding.Entry,
                isObject ? finding.Entry : ObjectIn(finding.Message),
                finding.Path.Length > 0 ? finding.Path : null,
                finding.Message,
                finding.Level == FindingLevel.Error ? "error" : "warning");
        })]);

    /// <summary>The first <c>ai.</c> object a message names.</summary>
    private static string? ObjectIn(string message) =>
        System.Text.RegularExpressions.Regex.Match(message, @"\bai\.[A-Za-z_][A-Za-z0-9_]*", System.Text.RegularExpressions.RegexOptions.None, TimeSpan.FromMilliseconds(100)) is { Success: true } match
            ? match.Value
            : null;

    /// <summary>The field of the API for a finding: <c>&lt;file&gt;#&lt;entryId&gt;.&lt;path&gt;</c> (E14 §3.3 4a).</summary>
    private static FieldError FieldOf(string folder, Finding finding)
    {
        var path = finding.Path.TrimStart('/', '$', '.').Replace('/', '.');
        var file = EntryFolders.Select(kind => $"{kind}/{finding.Entry}.yaml").FirstOrDefault(name => File.Exists(Path.Combine(folder, name)));
        var name = file is null
            ? finding.Entry + (path.Length > 0 ? "." + path : "")
            : $"{file}#{finding.Entry}" + (path.Length > 0 ? "." + path : "");
        return new(name, finding.Message);
    }

    private async Task<TenantAdminException> RejectAsync(
        string? version, string sha256, Actor actor, CataloguePublishOptions publish, IReadOnlyList<FieldError> errors, CancellationToken ct)
    {
        await LogAsync(version, sha256, "rejected", [.. errors.Select(error => $"{error.Field}: {error.Message}")], actor, ct);
        await AuditPublishedAsync(actor, AuditOutcome.Failed, version, null, publish, null, ct);
        return new TenantAdminException(TenantAdminError.ValidationFailed, "The bundle was not published; the active version is unchanged.") { Fields = errors };
    }

    private async Task LogAsync(string? version, string sha256, string outcome, IReadOnlyList<string> errors, Actor actor, CancellationToken ct)
    {
        try
        {
            await store.LogAsync(version, sha256, outcome, errors, actor.Name, time.GetUtcNow(), ct);
        }
        catch (RunStoreException ex)
        {
            throw new TenantAdminException(TenantAdminError.RegistryUnavailable, ex.Message);
        }
    }

    private Task AuditPublishedAsync(
        Actor actor, AuditOutcome outcome, string? version, string? status, CataloguePublishOptions publish, CatalogueValidation? validation, CancellationToken ct) =>
        AuditAsync("catalogue.published", actor, outcome, new()
        {
            ["version"] = version,
            ["status"] = status,
            ["dryRun"] = publish.DryRun,
            ["force"] = publish.Force,
            ["validateTenant"] = publish.ValidateTenant?.Identifier,
            ["validationPassed"] = validation?.Passed,
            ["issues"] = validation?.Issues.Count(issue => issue.Level == "error"),
        });

    private Task AuditActivatedAsync(Actor actor, string version, string? previous, CancellationToken ct) =>
        AuditAsync("catalogue.activated", actor, AuditOutcome.Succeeded, new() { ["version"] = version, ["previousVersion"] = previous });

    private async Task AuditAsync(string type, Actor actor, AuditOutcome outcome, Dictionary<string, object?> payload)
    {
        payload["actorType"] = actor.Type switch { ActorType.Cli => "cli", ActorType.AdminApi => "adminApi", _ => "system" };
        payload["osUser"] = actor.OsUser;
        try
        {
            await audit.WriteEventAsync(new(type, actor.Name, outcome) { Payload = payload }, CancellationToken.None);
        }
        catch (AuditWriteException ex)
        {
            throw new TenantAdminException(TenantAdminError.AuditUnavailable, ex.Message);
        }
    }

    /// <summary>This process uses a new Active version at once; the others within <c>Catalogue:PollSeconds</c>.</summary>
    private async Task RefreshAsync(CancellationToken ct)
    {
        try
        {
            await source.RefreshAsync(ct);
        }
        catch (Exception ex) when (ex is RunStoreException or InvalidOperationException or IOException)
        {
            // The poll tries again.
        }
    }

    private static async Task<byte[]> ReadAsync(Stream bundle, long max, CancellationToken ct)
    {
        using var copy = new MemoryStream();
        var buffer = new byte[81_920];
        int read;
        while ((read = await bundle.ReadAsync(buffer, ct)) > 0)
        {
            copy.Write(buffer, 0, read);
            if (copy.Length > max)
            {
                break; // one byte more is enough to refuse it
            }
        }

        return copy.ToArray();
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

    private static void CheckPage(int page, int pageSize)
    {
        if (page < 1 || pageSize is < 1 or > MaxPageSize)
        {
            throw new TenantAdminException(TenantAdminError.ValidationFailed, "Wrong page.")
            {
                Fields = [new(page < 1 ? "page" : "pageSize", page < 1 ? "must be 1 or more" : $"must be from 1 to {MaxPageSize}")],
            };
        }
    }

    private static void CheckActor(Actor actor)
    {
        var rules = new TenantRules();
        rules.Actor(actor);
        rules.ThrowIfInvalid();
    }

    private static void TryDelete(string folder)
    {
        try
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }
        }
        catch (IOException)
        {
            // temp files only
        }
        catch (UnauthorizedAccessException)
        {
            // temp files only
        }
    }
}
