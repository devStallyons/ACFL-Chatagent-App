using System.CommandLine;
using Colorfly.Agent.Catalogue.Loading;
using Colorfly.Agent.Core.Admin;
using Colorfly.Agent.Core.Catalogues;
using Colorfly.Agent.Core.Tenancy;
using Colorfly.Agent.Infrastructure.Catalogues;
using Microsoft.Extensions.DependencyInjection;

namespace Colorfly.Agent.Cli.Commands;

/// <summary>
/// Dynamic-report drafts (E14 §3.13, §5.2; E06 §3.8, §5.5, FR-CAT-013): <c>catalogue harvest</c>, which runs at once, and
/// <c>catalogue drafts list|show|edit|publish|reject</c>. They call the same services as <c>/admin/v1/tenants/{id}/catalogue/drafts</c>.
/// </summary>
internal static class CatalogueDraftCommands
{
    /// <summary>E06 §5.5: exit 2 when the database of the tenant cannot be reached.</summary>
    private const int NoConnection = 2;

    private const int MaxEditFileBytes = 256 * 1024;

    /// <summary>Adds the commands to <c>catalogue</c>.</summary>
    public static void AddTo(Command catalogue)
    {
        var harvest = new Command("harvest", "Read the dynamic-report registry of the tenant into drafts; never publishes anything")
        {
            Tenant(),
            new Option<bool>("--dry-run") { Description = "Count what would change and write nothing" },
            Actor(),
        };
        harvest.SetAction((result, ct) => CliServices.RunAsync(result.InvocationConfiguration.Error, services => HarvestAsync(services, result, ct)));

        var list = Define("list", "List the drafts by table, the newest revision first", ListAsync);
        var status = new Option<string>("--status") { Description = "Only drafts with this status" };
        status.AcceptOnlyFromAmong([.. DraftStatuses.All]);
        list.Add(status);
        list.Add(new Option<int>("--page") { Description = "Page, from 1", DefaultValueFactory = _ => 1 });
        list.Add(new Option<int>("--page-size") { Description = "Rows per page, 1-200", DefaultValueFactory = _ => 50 });

        var show = Define("show", "Show one draft with its proposed entry; every guess is marked suggested", ShowAsync, withDraft: true);

        var edit = Define("edit", "Change the reviewable fields with a YAML or JSON file, as the body of PATCH …/drafts/{draftId}", EditAsync, withDraft: true);
        edit.Add(new Option<string>("--file") { Description = "title, synonyms, allowedRoles, scopeColumn, freshnessDataset, unitScale, columns: {name: {unit, pii}}", HelpName = "path", Required = true });
        edit.Add(Actor());

        var publish = Define("publish", "Check the draft (BR-ADM-E14-25) and write it as YAML for a catalogue PR; the catalogue in use does not change", PublishAsync, withDraft: true);
        publish.Add(new Option<string>("--reviewer") { Description = "Name of the reviewer" });
        publish.Add(new Option<string>("--out") { Description = "Folder for the YAML (default: Catalogue:DraftExportPath)", HelpName = "dir" });
        publish.Add(Actor());

        var reject = Define("reject", "Reject the draft; a later harvest skips its registry row until the row changes", RejectAsync, withDraft: true);
        reject.Add(new Option<string>("--reason") { Description = "Why, at most 500 characters" });
        reject.Add(Actor());

        catalogue.Add(harvest);
        catalogue.Add(new Command("drafts", "Review the drafts of dynamic reports")
        {
            list,
            show,
            edit,
            publish,
            reject,
            Tenant(recursive: true),
        });
    }

    private static Option<string> Tenant(bool recursive = false) =>
        new("--tenant") { Description = "Public identifier of the tenant (tn_...)", HelpName = "identifier", Required = true, Recursive = recursive };

    private static Option<string> Actor() =>
        new("--actor") { Description = $"Who makes the change, for the audit trail (or environment variable {CliServices.ActorEnv})" };

    private static Command Define(
        string name, string description, Func<ICatalogueDraftAdmin, TenantContext, ParseResult, CancellationToken, Task<int>> action, bool withDraft = false)
    {
        var command = new Command(name, description);
        if (withDraft)
        {
            command.Add(new Option<string>("--draft") { Description = "Id of the draft, see catalogue drafts list", Required = true });
        }

        command.SetAction((result, ct) => CliServices.RunAsync(
            result.InvocationConfiguration.Error,
            services => action(services.GetRequiredService<ICatalogueDraftAdmin>(), CliServices.TenantOf(services, result), result, ct)));
        return command;
    }

    private static async Task<int> HarvestAsync(IServiceProvider services, ParseResult result, CancellationToken ct)
    {
        var actor = CliServices.ActorOf(result);
        var tenant = CliServices.TenantOf(services, result);
        var stderr = result.InvocationConfiguration.Error;
        try
        {
            var summary = await services.GetRequiredService<IDynamicReportHarvester>().HarvestAsync(tenant, result.GetValue<bool>("--dry-run"), actor, ct);
            await OutputOf(result).WriteAsync(
                summary,
                [
                    ("Created", summary.Created), ("Updated", summary.Updated), ("Unchanged", summary.Unchanged), ("Excluded", summary.Excluded),
                    ("Dry run", summary.DryRun ? "yes, nothing was written" : null),
                ]);
            return ExitCodes.Ok;
        }
        catch (AdminJobException ex)
        {
            await stderr.WriteLineAsync($"{ex.Message}; nothing was written");
            return ExitCodes.ValidationFailed;
        }
        catch (TenantDbUnavailableException ex)
        {
            await stderr.WriteLineAsync($"{TenantDbUnavailableException.ErrorCode}: {ex.Reason}. Nothing was written.");
            return NoConnection;
        }
    }

    private static async Task<int> ListAsync(ICatalogueDraftAdmin admin, TenantContext tenant, ParseResult result, CancellationToken ct)
    {
        var page = await admin.ListAsync(tenant, result.GetValue<string>("--status"), result.GetValue<int>("--page"), result.GetValue<int>("--page-size"), ct);
        await OutputOf(result).WriteRowsAsync(
            page.Items,
            ["Id", "Table", "Entry", "Revision", "Status", "Area", "Findings", "Updated"],
            draft => [draft.DraftId, draft.TableName, draft.Entry.Id, draft.Revision, draft.Status, draft.ExcludedArea, string.Join("; ", draft.Findings), draft.UpdatedAt]);
        return ExitCodes.Ok;
    }

    private static async Task<int> ShowAsync(ICatalogueDraftAdmin admin, TenantContext tenant, ParseResult result, CancellationToken ct)
    {
        var draft = await admin.GetAsync(tenant, DraftOf(result), ct);
        await WriteAsync(result, draft);
        if (!IsJson(result))
        {
            await result.InvocationConfiguration.Output.WriteAsync(DraftBuilder.WriteEntry(draft.Entry));
        }

        return ExitCodes.Ok;
    }

    private static async Task<int> EditAsync(ICatalogueDraftAdmin admin, TenantContext tenant, ParseResult result, CancellationToken ct)
    {
        var actor = CliServices.ActorOf(result);
        System.Text.Json.Nodes.JsonNode? body;
        try
        {
            var file = new FileInfo(result.GetValue<string>("--file")!);
            body = file.Length <= MaxEditFileBytes ? YamlJson.Read(await File.ReadAllTextAsync(file.FullName, ct)) : throw new IOException();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or FormatException)
        {
            await result.InvocationConfiguration.Error.WriteLineAsync("VALIDATION_FAILED: --file: cannot be read as YAML or JSON, or has more than 256 KB");
            return ExitCodes.ValidationFailed;
        }

        var draft = await admin.EditAsync(tenant, DraftOf(result), DraftEdit.Parse(body), actor, ct);
        await WriteAsync(result, draft);
        return ExitCodes.Ok;
    }

    private static async Task<int> PublishAsync(ICatalogueDraftAdmin admin, TenantContext tenant, ParseResult result, CancellationToken ct)
    {
        var actor = CliServices.ActorOf(result);
        var published = await admin.PublishAsync(tenant, DraftOf(result), result.GetValue<string>("--reviewer"), result.GetValue<string>("--out"), actor, ct);
        await OutputOf(result).WriteAsync(
            published,
            [("Draft", published.Draft.DraftId), ("Entry", published.Draft.Entry.Id), ("Status", published.Draft.Status), ("Reviewer", published.Draft.ReviewedBy), ("Written", published.Path)]);
        return ExitCodes.Ok;
    }

    private static async Task<int> RejectAsync(ICatalogueDraftAdmin admin, TenantContext tenant, ParseResult result, CancellationToken ct)
    {
        var actor = CliServices.ActorOf(result);
        var draft = await admin.RejectAsync(tenant, DraftOf(result), result.GetValue<string>("--reason"), actor, ct);
        await WriteAsync(result, draft);
        return ExitCodes.Ok;
    }

    private static Task WriteAsync(ParseResult result, CatalogueDraft draft) => OutputOf(result).WriteAsync(
        draft,
        [
            ("Draft", draft.DraftId), ("Table", draft.TableName), ("Report", draft.ReportName), ("Entry", draft.Entry.Id), ("Revision", draft.Revision),
            ("Status", draft.Status), ("Area", draft.ExcludedArea), ("Findings", draft.Findings.Count == 0 ? null : string.Join("; ", draft.Findings)),
            ("Reviewed by", draft.ReviewedBy), ("Reason", draft.Reason), ("Exported", draft.ExportPath), ("Updated", draft.UpdatedAt),
        ]);

    /// <summary>An id that is no GUID is a draft that does not exist.</summary>
    private static Guid DraftOf(ParseResult result) =>
        Guid.TryParseExact(result.GetValue<string>("--draft"), "D", out var id)
            ? id
            : throw new TenantAdminException(TenantAdminError.NotFound, "The tenant has no draft with this id.");

    private static bool IsJson(ParseResult result) => result.GetValue<string>("--format") == "json";

    private static TenantOutput OutputOf(ParseResult result) => new(result.InvocationConfiguration.Output, IsJson(result));
}
