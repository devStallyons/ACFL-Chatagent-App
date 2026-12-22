using System.CommandLine;
using System.Text.Json.Nodes;
using Colorfly.Agent.Catalogue.Bundles;
using Colorfly.Agent.Core.Catalogues;
using Colorfly.Agent.Core.Tenancy;
using Colorfly.Agent.Infrastructure.Tenancy;
using Microsoft.Extensions.DependencyInjection;

namespace Colorfly.Agent.Cli.Commands;

/// <summary>
/// Versions of the catalogue and the overrides per tenant (E14 §3.3, §5.2; E06 §3.4, §3.5): <c>catalogue bundle</c>, <c>publish</c>,
/// <c>list</c>, <c>active</c>, <c>activate</c> and <c>entry ...</c>. They call the same services as <c>/admin/v1</c>.
/// </summary>
internal static class CatalogueVersionCommands
{
    private const int MaxOverrideFileBytes = 64 * 1024;

    /// <summary>Adds the commands to <c>catalogue</c>.</summary>
    public static void AddTo(Command catalogue)
    {
        var bundle = new Command("bundle", "Zip a catalogue folder with its manifest, as CI does for a tagged commit")
        {
            new Option<string>("--out") { Description = "The zip to write", HelpName = "file", Required = true },
            new Option<string>("--git-sha") { Description = "The commit of the files (7-40 hex digits)", HelpName = "sha", Required = true },
        };
        bundle.SetAction(BundleAsync);

        var publish = Define("publish", "Check a bundle and store it as a new version; it becomes Active unless the check against a tenant fails", PublishAsync);
        publish.Add(new Option<string>("--bundle") { Description = "The zip, at most 10 MB", HelpName = "file", Required = true });
        publish.Add(new Option<string>("--validate-tenant") { Description = "Check the views of this tenant (tn_...) first", HelpName = "identifier" });
        publish.Add(new Option<bool>("--dry-run") { Description = "Store the version as Validated and do not activate it" });
        publish.Add(new Option<bool>("--force") { Description = "Activate even when the check against the tenant found issues" });
        publish.Add(Actor());

        var list = Define("list", "List the versions with status, publisher and time", ListAsync);
        list.Add(new Option<bool>("--publications") { Description = "List every publish attempt instead, also the rejected ones" });
        list.Add(new Option<int>("--page") { Description = "Page, from 1", DefaultValueFactory = _ => 1 });
        list.Add(new Option<int>("--page-size") { Description = "Rows per page, 1-200", DefaultValueFactory = _ => 50 });

        var active = Define("active", "Show the Active version and its entries", ActiveAsync);

        var activate = Define("activate", "Make a stored version the Active one, for example to roll back", ActivateAsync);
        activate.Add(new Option<string>("--version") { Description = "The version, see catalogue list", Required = true });
        activate.Add(Actor());

        catalogue.Add(bundle);
        catalogue.Add(publish);
        catalogue.Add(list);
        catalogue.Add(active);
        catalogue.Add(activate);
        catalogue.Add(EntryCommands());
    }

    /// <summary><c>catalogue validate --tenant --version</c>: a stored version against the views of a tenant (E14 §5.2).</summary>
    public static Task<int> ValidateVersionAsync(ParseResult result, string? version, CancellationToken ct) => CliServices.RunAsync(
        result.InvocationConfiguration.Error,
        async services =>
        {
            var name = result.GetValue<string>("--actor") ?? Environment.GetEnvironmentVariable(CliServices.ActorEnv);
            var actor = new Actor(string.IsNullOrWhiteSpace(name) ? Environment.UserName : name, ActorType.Cli, Environment.UserName);
            var validation = await services.GetRequiredService<ICatalogueAdmin>().ValidateAsync(CliServices.TenantOf(services, result), version, actor, ct);
            await OutputOf(result).WriteRowsAsync(
                validation.Issues, ["Entry", "Object", "Column", "Level", "Problem"], issue => [issue.EntryId, issue.DbObject, issue.Column, issue.Level, issue.Problem]);
            if (!IsJson(result))
            {
                await result.InvocationConfiguration.Output.WriteLineAsync(validation.Passed ? "Passed" : "Failed");
            }

            return validation.Passed ? ExitCodes.Ok : ExitCodes.ValidationFailed;
        });

    private static Command EntryCommands()
    {
        var list = DefineEntry("list", "List the overrides of the tenant", ListOverridesAsync, withEntry: false);
        var enable = DefineEntry("enable", "Show the entry to the users of the tenant again", (admin, tenant, result, ct) => SetAsync(admin, tenant, result, CatalogueOverrideChange.Enable(true), ct));
        var disable = DefineEntry("disable", "Hide the entry from the users of the tenant", (admin, tenant, result, ct) => SetAsync(admin, tenant, result, CatalogueOverrideChange.Enable(false), ct));
        var set = DefineEntry("set", "Change the override with a JSON file {enabled?, synonyms?, valueSynonyms?}", SetFromFileAsync);
        set.Add(new Option<string>("--file") { Description = "JSON as the body of PUT .../catalogue-overrides/{entryId}", HelpName = "path", Required = true });
        var clear = DefineEntry("clear", "Delete the override; the entry is as in the catalogue again", ClearAsync);
        return new Command("entry", "Per-tenant overrides of catalogue entries")
        {
            list,
            enable,
            disable,
            set,
            clear,
            new Option<string>("--tenant") { Description = "Public identifier of the tenant (tn_...)", HelpName = "identifier", Recursive = true, Required = true },
        };
    }

    private static Command Define(string name, string description, Func<IServiceProvider, ParseResult, CancellationToken, Task<int>> action)
    {
        var command = new Command(name, description);
        command.SetAction((result, ct) => CliServices.RunAsync(result.InvocationConfiguration.Error, services => action(services, result, ct)));
        return command;
    }

    private static Command DefineEntry(
        string name, string description, Func<ICatalogueOverrideAdmin, TenantContext, ParseResult, CancellationToken, Task<int>> action, bool withEntry = true)
    {
        var command = new Command(name, description);
        if (withEntry)
        {
            command.Add(new Option<string>("--entry") { Description = "Id of a report, metric or dimension", Required = true });
            command.Add(Actor());
        }

        command.SetAction((result, ct) => CliServices.RunAsync(
            result.InvocationConfiguration.Error,
            services => action(services.GetRequiredService<ICatalogueOverrideAdmin>(), CliServices.TenantOf(services, result), result, ct)));
        return command;
    }

    private static Option<string> Actor() =>
        new("--actor") { Description = $"Who makes the change, for the audit trail (or environment variable {CliServices.ActorEnv})" };

    private static async Task<int> BundleAsync(ParseResult result, CancellationToken ct)
    {
        var (stdout, stderr) = (result.InvocationConfiguration.Output, result.InvocationConfiguration.Error);
        var folder = result.GetValue<string>("--path") ?? Path.Combine(CliServices.DataRoot(), "catalogue");
        var target = result.GetValue<string>("--out")!;
        try
        {
            using var zip = new MemoryStream();
            CatalogueBundle.Build(folder, result.GetValue<string>("--git-sha")!, zip);
            await File.WriteAllBytesAsync(target, zip.ToArray(), ct);
            var opened = CatalogueBundle.Open(zip.ToArray());
            await OutputOf(result).WriteAsync(
                new { opened.Version, Semver = opened.Manifest.Version, opened.Manifest.GitSha, opened.Sha256, Bytes = zip.Length, File = target },
                [("Version", opened.Version), ("Files", opened.Manifest.Files.Count), ("Bytes", zip.Length), ("Written", target)]);
            return ExitCodes.Ok;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or CatalogueBundleException)
        {
            await stderr.WriteLineAsync($"VALIDATION_FAILED: {ex.Message}");
            await stdout.FlushAsync(ct);
            return ExitCodes.ValidationFailed;
        }
    }

    private static async Task<int> PublishAsync(IServiceProvider services, ParseResult result, CancellationToken ct)
    {
        var actor = CliServices.ActorOf(result);
        Stream bundle;
        try
        {
            bundle = File.OpenRead(result.GetValue<string>("--bundle")!);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            await result.InvocationConfiguration.Error.WriteLineAsync("VALIDATION_FAILED: --bundle: the file cannot be read");
            return ExitCodes.ValidationFailed;
        }

        await using (bundle)
        {
            var tenant = result.GetValue<string>("--validate-tenant") is { } identifier
                ? services.GetRequiredService<TenantLoader>().Load(identifier)
                : null;
            var published = await services.GetRequiredService<ICatalogueAdmin>().PublishAsync(
                bundle, new(tenant, result.GetValue<bool>("--dry-run"), result.GetValue<bool>("--force")), actor, ct);
            await OutputOf(result).WriteAsync(
                published,
                [
                    ("Version", published.Version), ("Status", published.Status), ("Git SHA", published.GitSha),
                    ("Entries", $"{published.Entries.Reports} reports, {published.Entries.Metrics} metrics, {published.Entries.Dimensions} dimensions"),
                    ("Validation", published.Validation is { } check ? (check.Passed ? "passed" : $"failed, {check.Issues.Count} issues") : null),
                    ("Already stored", published.AlreadyStored ? "yes" : null),
                    .. published.Warnings.Select(warning => ("Warning", (object?)warning)),
                    .. (published.Validation?.Issues ?? []).Select(issue => ("Issue", (object?)$"{issue.EntryId ?? issue.DbObject}: {issue.Problem}")),
                ]);
            // Exit 4 when the check against the tenant kept the version from becoming Active; with --force it is Active.
            return published.Validation is { Passed: false } && published.Status != "Active" ? ExitCodes.TestFailed : ExitCodes.Ok;
        }
    }

    private static async Task<int> ListAsync(IServiceProvider services, ParseResult result, CancellationToken ct)
    {
        var admin = services.GetRequiredService<ICatalogueAdmin>();
        var (page, size) = (result.GetValue<int>("--page"), result.GetValue<int>("--page-size"));
        if (result.GetValue<bool>("--publications"))
        {
            var attempts = await admin.ListPublicationsAsync(page, size, ct);
            await OutputOf(result).WriteRowsAsync(
                attempts.Items,
                ["Id", "Version", "Outcome", "By", "At", "Errors"],
                attempt => [attempt.PublicationId, attempt.Version, attempt.Outcome, attempt.PublishedBy, attempt.PublishedAt, string.Join("; ", attempt.Errors)]);
            return ExitCodes.Ok;
        }

        var versions = await admin.ListVersionsAsync(page, size, ct);
        await OutputOf(result).WriteRowsAsync(
            versions.Items,
            ["Version", "Status", "Published by", "Published", "Activated"],
            version => [version.Version, version.Status, version.PublishedBy, version.PublishedAt, version.ActivatedAt]);
        return ExitCodes.Ok;
    }

    private static async Task<int> ActiveAsync(IServiceProvider services, ParseResult result, CancellationToken ct)
    {
        var admin = services.GetRequiredService<ICatalogueAdmin>();
        var active = await admin.GetActiveAsync(ct);
        await OutputOf(result).WriteAsync(
            active,
            [("Version", active.Version), ("Source", active.Source), ("Published", active.PublishedAt), ("Entries", active.EntryIds.Count)]);
        return ExitCodes.Ok;
    }

    private static async Task<int> ActivateAsync(IServiceProvider services, ParseResult result, CancellationToken ct)
    {
        var admin = services.GetRequiredService<ICatalogueAdmin>();
        var version = await admin.ActivateAsync(result.GetValue<string>("--version")!, CliServices.ActorOf(result), ct);
        await OutputOf(result).WriteAsync(new { version.Version, version.Status }, [("Version", version.Version), ("Status", version.Status)]);
        return ExitCodes.Ok;
    }

    private static async Task<int> ListOverridesAsync(ICatalogueOverrideAdmin admin, TenantContext tenant, ParseResult result, CancellationToken ct)
    {
        var overrides = await admin.ListAsync(tenant, ct);
        await OutputOf(result).WriteRowsAsync(
            overrides,
            ["Entry", "Kind", "Enabled", "Synonyms", "Values", "Updated by", "Updated"],
            item => [item.EntryId, item.EntryKind, item.Enabled, Count(item.Synonyms), item.ValueSynonyms?.Count, item.UpdatedBy, item.UpdatedAt]);
        return ExitCodes.Ok;

        static int? Count(OverrideSynonyms? synonyms) => synonyms is null ? null : synonyms.En.Count + synonyms.Hi.Count + synonyms.Hinglish.Count;
    }

    private static async Task<int> SetAsync(ICatalogueOverrideAdmin admin, TenantContext tenant, ParseResult result, CatalogueOverrideChange change, CancellationToken ct)
    {
        var entry = result.GetValue<string>("--entry")!;
        var after = await admin.SetAsync(tenant, entry, change, CliServices.ActorOf(result), ct);
        await WriteAsync(result, after);
        return ExitCodes.Ok;
    }

    private static async Task<int> SetFromFileAsync(ICatalogueOverrideAdmin admin, TenantContext tenant, ParseResult result, CancellationToken ct)
    {
        JsonNode? body;
        try
        {
            var file = new FileInfo(result.GetValue<string>("--file")!);
            body = file.Length <= MaxOverrideFileBytes ? JsonNode.Parse(await File.ReadAllTextAsync(file.FullName, ct)) : throw new IOException();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or System.Text.Json.JsonException)
        {
            await result.InvocationConfiguration.Error.WriteLineAsync("VALIDATION_FAILED: --file: cannot be read as JSON, or has more than 64 KB");
            return ExitCodes.ValidationFailed;
        }

        return await SetAsync(admin, tenant, result, CatalogueOverrideChange.Parse(body), ct);
    }

    private static async Task<int> ClearAsync(ICatalogueOverrideAdmin admin, TenantContext tenant, ParseResult result, CancellationToken ct)
    {
        var entry = result.GetValue<string>("--entry")!;
        await admin.DeleteAsync(tenant, entry, CliServices.ActorOf(result), ct);
        await OutputOf(result).WriteAsync(new { EntryId = entry, Result = "deleted" }, [("Entry", entry), ("Result", "deleted")]);
        return ExitCodes.Ok;
    }

    private static Task WriteAsync(ParseResult result, CatalogueOverride after) => OutputOf(result).WriteAsync(
            after,
            [
                ("Entry", after.EntryId), ("Kind", after.EntryKind), ("Enabled", after.Enabled),
                ("Synonyms", after.Synonyms is { } synonyms ? string.Join(", ", synonyms.En.Concat(synonyms.Hi).Concat(synonyms.Hinglish)) : null),
                ("Values", after.ValueSynonyms is { } values ? string.Join(", ", values.Select(pair => $"{pair.Key}={pair.Value}")) : null),
                ("Updated by", after.UpdatedBy), ("Updated", after.UpdatedAt),
            ]);

    private static bool IsJson(ParseResult result) => result.GetValue<string>("--format") == "json";

    private static TenantOutput OutputOf(ParseResult result) => new(result.InvocationConfiguration.Output, IsJson(result));
}
