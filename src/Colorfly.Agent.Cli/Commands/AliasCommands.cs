using System.CommandLine;
using Colorfly.Agent.Core.Places;
using Colorfly.Agent.Core.Tenancy;
using Microsoft.Extensions.DependencyInjection;

namespace Colorfly.Agent.Cli.Commands;

/// <summary><c>alias ...</c>: what the names of places stand for in the data of a tenant (E06 §3.9, E14 §3.12).</summary>
internal static class AliasCommands
{
    private const int MaxFileBytes = 2_000_000;

    public static Command Create()
    {
        var add = Define("add", "Add a name", AddAsync);
        AddFields(add);

        var import = Define("import", "Add all names of a CSV file, or none", ImportAsync);
        import.Add(new Option<string>("--file") { Description = "CSV with the columns alias,language,targetType,targetCode,label", HelpName = "path", Required = true });
        import.Add(new Option<bool>("--dry-run") { Description = "Only check the file" });

        var list = Define("list", "List the names", ListAsync);
        list.Add(TargetType());
        list.Add(new Option<string>("--search") { Description = "Part of a name, a code or a label" });

        var update = Define("update", "Change the given fields of a name", UpdateAsync);
        update.Add(Id());
        AddFields(update);

        var delete = Define("delete", "Delete a name", DeleteAsync);
        delete.Add(Id());

        var output = new Option<string>("--output") { Description = "table or json", Recursive = true, DefaultValueFactory = _ => "table" };
        output.AcceptOnlyFromAmong("table", "json");
        return new Command("alias", "Place names of a tenant")
        {
            add,
            import,
            list,
            update,
            delete,
            output,
            new Option<string>("--tenant") { Description = "Public identifier of the tenant (tn_...)", HelpName = "identifier", Recursive = true, Required = true },
            new Option<string>("--actor") { Description = $"Who makes the change, for the audit trail (or environment variable {CliServices.ActorEnv})", Recursive = true },
        };
    }

    private static Command Define(string name, string description, Func<IPlaceAliasAdmin, TenantContext, ParseResult, CancellationToken, Task<int>> action)
    {
        var command = new Command(name, description);
        command.SetAction((result, ct) => CliServices.RunAsync(
            result.InvocationConfiguration.Error,
            services => action(services.GetRequiredService<IPlaceAliasAdmin>(), CliServices.TenantOf(services, result), result, ct)));
        return command;
    }

    private static void AddFields(Command command)
    {
        command.Add(new Option<string>("--alias") { Description = "The name, 1-100 characters" });
        command.Add(new Option<string>("--language") { Description = "en, hi or hinglish" });
        command.Add(TargetType());
        command.Add(new Option<string>("--target-code") { Description = "Code of the branch, or the first 1-10 characters of the dealer codes" });
        command.Add(new Option<string>("--label") { Description = "What the user sees (default: the name)" });
    }

    private static Option<string> TargetType() => new("--target-type") { Description = "sh_branch, dealer_code_prefix or state (not in the data yet)" };

    private static Option<Guid> Id() => new("--id") { Description = "Id of the name, see alias list", Required = true };

    private static PlaceAliasInput InputOf(ParseResult result) => new()
    {
        Alias = result.GetValue<string>("--alias"),
        Language = result.GetValue<string>("--language"),
        TargetType = result.GetValue<string>("--target-type"),
        TargetCode = result.GetValue<string>("--target-code"),
        Label = result.GetValue<string>("--label"),
    };

    private static async Task<int> AddAsync(IPlaceAliasAdmin admin, TenantContext tenant, ParseResult result, CancellationToken ct)
    {
        await WriteAsync(result, await admin.AddAsync(tenant, InputOf(result), CliServices.ActorOf(result), ct));
        return ExitCodes.Ok;
    }

    private static async Task<int> UpdateAsync(IPlaceAliasAdmin admin, TenantContext tenant, ParseResult result, CancellationToken ct)
    {
        await WriteAsync(result, await admin.UpdateAsync(tenant, result.GetValue<Guid>("--id"), InputOf(result), CliServices.ActorOf(result), ct));
        return ExitCodes.Ok;
    }

    private static async Task<int> DeleteAsync(IPlaceAliasAdmin admin, TenantContext tenant, ParseResult result, CancellationToken ct)
    {
        var id = result.GetValue<Guid>("--id");
        await admin.DeleteAsync(tenant, id, CliServices.ActorOf(result), ct);
        await OutputOf(result).WriteAsync(new { Id = id, Result = "deleted" }, [("Result", "deleted")]);
        return ExitCodes.Ok;
    }

    private static async Task<int> ListAsync(IPlaceAliasAdmin admin, TenantContext tenant, ParseResult result, CancellationToken ct)
    {
        var (type, search) = (result.GetValue<string>("--target-type"), result.GetValue<string>("--search"));
        var aliases = (await admin.ListAsync(tenant, ct)).Where(alias => (type is null || alias.TargetType == type)
            && (search is null || new[] { alias.Alias, alias.TargetCode, alias.Label }.Any(text => text?.Contains(search, StringComparison.OrdinalIgnoreCase) == true))).ToList();
        await OutputOf(result).WriteRowsAsync(
            aliases,
            ["Id", "Name", "Language", "Target type", "Code", "Label"],
            alias => [alias.Id, alias.Alias, alias.Language, alias.TargetType, alias.TargetCode, alias.Label]);
        return ExitCodes.Ok;
    }

    private static async Task<int> ImportAsync(IPlaceAliasAdmin admin, TenantContext tenant, ParseResult result, CancellationToken ct)
    {
        var actor = CliServices.ActorOf(result);
        string csv;
        try
        {
            var file = new FileInfo(result.GetValue<string>("--file") ?? "");
            csv = file.Length <= MaxFileBytes ? await File.ReadAllTextAsync(file.FullName, ct) : throw new IOException();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            await result.InvocationConfiguration.Error.WriteLineAsync("VALIDATION_FAILED: --file: cannot be read, or has more than 2 MB");
            return ExitCodes.ValidationFailed;
        }

        var dryRun = result.GetValue<bool>("--dry-run");
        var report = await admin.ImportAsync(tenant, csv, dryRun, actor, ct);
        await OutputOf(result).WriteAsync(
            report,
            [("Accepted", report.Accepted), ("Rejected", report.Rejected.Count), ("Stored", report.Stored),
                .. report.Rejected.Select(row => ($"Line {row.Line}", (object?)row.Reason))]);
        return report.Rejected.Count > 0 ? ExitCodes.ValidationFailed : ExitCodes.Ok;
    }

    private static TenantOutput OutputOf(ParseResult result) => new(result.InvocationConfiguration.Output, result.GetValue<string>("--output") == "json");

    private static Task WriteAsync(ParseResult result, PlaceAlias alias) => OutputOf(result).WriteAsync(
        alias,
        [("Id", alias.Id), ("Name", alias.Alias), ("Language", alias.Language), ("Target type", alias.TargetType), ("Code", alias.TargetCode), ("Label", alias.Label)]);
}
