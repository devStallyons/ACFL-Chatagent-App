using System.CommandLine;
using System.Diagnostics;
using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using Colorfly.Agent.Catalogue;
using Colorfly.Agent.Catalogue.Loading;
using Colorfly.Agent.Catalogue.Model;
using Colorfly.Agent.Core.Audit;
using Colorfly.Agent.Core.Tenancy;
using Colorfly.Agent.Infrastructure.Catalogues;
using Microsoft.Extensions.DependencyInjection;

namespace Colorfly.Agent.Cli.Commands;

/// <summary>
/// <c>catalogue validate</c> and <c>catalogue show</c> (E06 §3.3, §5.5). They change nothing. The versions and the overrides per
/// tenant are in <see cref="CatalogueVersionCommands"/>.
/// </summary>
internal static class CatalogueCommands
{
    /// <summary>The check itself was not possible: wrong usage or no connection.</summary>
    private const int NotChecked = 2;

    private const string DefaultRoot = "/app/data";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static Command Create()
    {
        var format = new Option<string>("--format") { Description = "text or json", Recursive = true, DefaultValueFactory = _ => "text" };
        format.AcceptOnlyFromAmong("text", "json");

        var validate = new Command("validate", "Check the catalogue files, and with --tenant also the views of that database")
        {
            new Option<string>("--tenant") { Description = "Public identifier of a tenant (tn_...)", HelpName = "identifier" },
            new Option<string>("--actor") { Description = $"Who checks, for the audit trail (or environment variable {CliServices.ActorEnv}; default: the OS user)" },
            new Option<string>("--version") { Description = "Check this stored version (see catalogue list) instead of the files; needs --tenant" },
        };
        validate.SetAction(ValidateAsync);

        var show = new Command("show", "Show the version and the entries of the catalogue")
        {
            new Option<string>("--id") { Description = "Show only this entry, with its details" },
        };
        show.SetAction(ShowAsync);

        var catalogue = new Command("catalogue", "Reports and metrics that the agent can use")
        {
            validate,
            show,
            format,
            new Option<string>("--path") { Description = "Folder with catalogue.yaml (default: catalogue in Colorfly:DataRoot)", HelpName = "folder", Recursive = true },
        };
        CatalogueVersionCommands.AddTo(catalogue);
        CatalogueDraftCommands.AddTo(catalogue);
        return catalogue;
    }

    private static async Task<int> ValidateAsync(ParseResult result, CancellationToken ct)
    {
        var (stdout, stderr) = (result.InvocationConfiguration.Output, result.InvocationConfiguration.Error);
        if (result.GetValue<string>("--version") is { } version)
        {
            if (result.GetValue<string>("--tenant") is null)
            {
                await stderr.WriteLineAsync("VALIDATION_FAILED: --tenant: is required with --version");
                return NotChecked;
            }

            return await CatalogueVersionCommands.ValidateVersionAsync(result, version, ct);
        }

        var started = Stopwatch.GetTimestamp();
        var folder = FolderOf(result);
        if (!CatalogueLoader.Exists(folder))
        {
            await stderr.WriteLineAsync("VALIDATION_FAILED: --path: the folder has no catalogue.yaml");
            return NotChecked;
        }

        CatalogueLoadResult? load = null;
        if (result.GetValue<string>("--tenant") is null)
        {
            load = CatalogueValidator.Load(folder, IsDevelopment);
        }
        else
        {
            var exit = await CliServices.RunAsync(stderr, async services =>
            {
                var name = result.GetValue<string>("--actor") ?? Environment.GetEnvironmentVariable(CliServices.ActorEnv);
                var actor = new Actor(string.IsNullOrWhiteSpace(name) ? Environment.UserName : name, ActorType.Cli, Environment.UserName);
                try
                {
                    load = await services.GetRequiredService<CatalogueValidator>().LoadAsync(folder, IsDevelopment, CliServices.TenantOf(services, result), actor, ct);
                }
                catch (TenantDbUnavailableException)
                {
                    await stderr.WriteLineAsync("TENANT_DB_UNAVAILABLE: cannot connect to tenant DB");
                }
                catch (AuditWriteException ex)
                {
                    await stderr.WriteLineAsync($"AUDIT_UNAVAILABLE: {ex.Message}");
                }

                return ExitCodes.Ok;
            });
            if (exit != ExitCodes.Ok || load is null)
            {
                return NotChecked;
            }
        }

        await WriteAsync(stdout, result, load, Stopwatch.GetElapsedTime(started));
        return load.Snapshot is null ? ExitCodes.ValidationFailed : ExitCodes.Ok;
    }

    private static async Task WriteAsync(TextWriter stdout, ParseResult result, CatalogueLoadResult load, TimeSpan duration)
    {
        var errors = load.Findings.Where(finding => finding.Level == FindingLevel.Error).ToList();
        var warnings = load.Findings.Where(finding => finding.Level == FindingLevel.Warning).ToList();
        if (IsJson(result))
        {
            await stdout.WriteLineAsync(JsonSerializer.Serialize(
                new
                {
                    load.Snapshot?.Version,
                    Errors = errors.Select(finding => new { finding.Entry, finding.Path, finding.Message }),
                    Warnings = warnings.Select(finding => new { finding.Entry, finding.Path, finding.Message }),
                    load.CheckedObjects,
                    DurationMs = (long)duration.TotalMilliseconds,
                },
                Json));
            return;
        }

        foreach (var finding in errors.Concat(warnings))
        {
            await stdout.WriteLineAsync(finding.ToString());
        }

        await stdout.WriteLineAsync(string.Create(
            CultureInfo.InvariantCulture,
            $"{(load.Snapshot is { } snapshot ? $"Catalogue {snapshot.Version} is valid" : "The catalogue is not valid")}: {load.CheckedObjects} objects checked, {errors.Count} errors, {warnings.Count} warnings, {duration.TotalMilliseconds:F0} ms"));
    }

    private static async Task<int> ShowAsync(ParseResult result, CancellationToken ct)
    {
        var (stdout, stderr) = (result.InvocationConfiguration.Output, result.InvocationConfiguration.Error);
        var folder = FolderOf(result);
        if (!CatalogueLoader.Exists(folder) || CatalogueValidator.Load(folder, acceptPlaceholders: true).Snapshot is not { } snapshot)
        {
            await stderr.WriteLineAsync("VALIDATION_FAILED: there is no valid catalogue; see catalogue validate");
            return ExitCodes.ValidationFailed;
        }

        var content = snapshot.Content;
        var entries = content.Reports.Values.Select(entry => (Kind: "report", Entry: (CatalogueEntry)entry, entry.Description))
            .Concat(content.Metrics.Values.Select(entry => (Kind: "metric", Entry: (CatalogueEntry)entry, entry.Description))).ToList();
        if (result.GetValue<string>("--id") is { } id)
        {
            var found = entries.Find(entry => entry.Entry.Id == id);
            if (found.Entry is null)
            {
                await stderr.WriteLineAsync("NOT_FOUND: the catalogue has no report or metric with this id");
                return ExitCodes.NotFound;
            }

            entries = [found];
        }

        var isJson = IsJson(result);
        if (isJson)
        {
            await stdout.WriteLineAsync(JsonSerializer.Serialize(new { snapshot.Version, Entries = entries.Select(Summary) }, Json));
            return ExitCodes.Ok;
        }

        await stdout.WriteLineAsync($"Catalogue {snapshot.Version}: {content.Reports.Count} reports, {content.Metrics.Count} metrics, {content.Dimensions.Count} dimensions");
        foreach (var (kind, entry, description) in entries)
        {
            await stdout.WriteLineAsync($"{kind}  {entry.Id,-32}{entry.Title.En} ({entry.Status.ToString().ToLowerInvariant()}; {string.Join(", ", entry.AllowedRoles)})");
            if (entries.Count == 1)
            {
                await stdout.WriteLineAsync($"  {description.En}");
                await stdout.WriteLineAsync($"  {string.Join(", ", entry.Synonyms.All)}");
            }
        }

        return ExitCodes.Ok;

        object Summary((string Kind, CatalogueEntry Entry, LocalText Description) item) => new
        {
            item.Kind, item.Entry.Id, Title = item.Entry.Title.En, Description = item.Description.En, Status = item.Entry.Status.ToString().ToLowerInvariant(),
            item.Entry.AllowedRoles, Synonyms = item.Entry.Synonyms.All,
        };
    }

    /// <summary>As in the service: views that no DBA has reviewed are only accepted in development.</summary>
    private static bool IsDevelopment => string.Equals(
        Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT") ?? Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT"), "Development", StringComparison.OrdinalIgnoreCase);

    private static bool IsJson(ParseResult result) => result.GetValue<string>("--format") == "json";

    private static string FolderOf(ParseResult result) =>
        result.GetValue<string>("--path") ?? Path.Combine(CliServices.Configuration()["Colorfly:DataRoot"] ?? DefaultRoot, "catalogue");
}
