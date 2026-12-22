using System.CommandLine;
using System.Globalization;
using Colorfly.Agent.Core.Tenancy;
using Microsoft.Extensions.DependencyInjection;

namespace Colorfly.Agent.Cli.Commands;

/// <summary>
/// <c>role-policy show|set|reset</c>: tiers, PII access and catalogue visibility per portal role in a tenant (E14 §3.11
/// steps 1-4, DR-0233), and <c>role-policy admins list|add|remove</c>: the user codes that may use the role ADMIN (step 5,
/// DR-0234). The admin API has the same operations under <c>/admin/v1/tenants/{identifier}/role-policy</c>.
/// </summary>
internal static class RolePolicyCommands
{
    public static Command Create()
    {
        var show = Policy("show", "Show the policy of every portal role, with its source (default or tenant)", async (admin, identifier, result, ct) =>
            (await admin.GetPolicyAsync(identifier, ct)).Rows);

        var set = Policy("set", "Change the policy of one role; options left out stay as they are", async (admin, identifier, result, ct) =>
            [await admin.SetPolicyAsync(identifier, result.GetValue<string>("--role") ?? "", ChangeOf(result), CliServices.ActorOf(result), ct)]);
        set.Add(new Option<string>("--role") { Description = "Portal role, as in X-Colorfly-Role (case-sensitive)", Required = true });
        set.Add(new Option<string>("--tiers") { Description = "Tiers the role may use, for example 1,2 (1 cannot be removed)" });
        set.Add(new Option<bool?>("--pii-unmasked") { Description = "true shows personal data unmasked; only for ADMIN" });
        set.Add(new Option<string>("--catalogue") { Description = "all, or catalogue tags separated by commas" });

        var reset = Policy("reset", "Go back to the default of one role, or of every role; the ADMIN allow-list stays", (admin, identifier, result, ct) =>
            admin.ResetPolicyAsync(identifier, result.GetValue<string>("--role"), CliServices.ActorOf(result), ct));
        reset.Add(new Option<string>("--role") { Description = "Only this portal role" });

        var list = Define("list", "List the user codes that may use the role ADMIN", async (admin, identifier, result, ct) =>
            (await admin.GetAsync(identifier, ct)).Settings.AdminAllowList);

        var add = Define("add", "Let a user code use the role ADMIN; a code on the list is no change", (admin, identifier, result, ct) =>
            admin.ChangeAdminAllowListAsync(identifier, result.GetValue<string>("--user-code") ?? "", add: true, CliServices.ActorOf(result), ct));
        add.Add(UserCode());

        var remove = Define("remove", "Take a user code off the list", (admin, identifier, result, ct) =>
            admin.ChangeAdminAllowListAsync(identifier, result.GetValue<string>("--user-code") ?? "", add: false, CliServices.ActorOf(result), ct));
        remove.Add(UserCode());

        var output = new Option<string>("--output") { Description = "table or json", Recursive = true, DefaultValueFactory = _ => "table" };
        output.AcceptOnlyFromAmong("table", "json");
        var admins = new Command("admins", "The ADMIN allow-list of a tenant: only these codes see all rows with the role ADMIN") { list, add, remove };
        return new Command("role-policy", "What the portal roles of a tenant may do")
        {
            show,
            set,
            reset,
            admins,
            output,
            new Option<string>("--tenant") { Description = "Public identifier of the tenant (tn_...)", HelpName = "identifier", Recursive = true, Required = true },
            new Option<string>("--actor") { Description = $"Who makes the change, for the audit trail (or environment variable {CliServices.ActorEnv})", Recursive = true },
        };
    }

    /// <summary>The options of <c>set</c>; a value that is not a list of whole numbers is refused like any other wrong field.</summary>
    private static RolePolicyChange ChangeOf(ParseResult result)
    {
        IReadOnlyList<int>? tiers = null;
        if (result.GetValue<string>("--tiers") is { } text)
        {
            var parts = text.Split(',', StringSplitOptions.TrimEntries);
            var numbers = parts.Select(part => int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var tier) ? tier : (int?)null).ToList();
            tiers = numbers.All(tier => tier is not null)
                ? [.. numbers.Select(tier => tier!.Value)]
                : throw new TenantAdminException(TenantAdminError.ValidationFailed, "Nothing was changed.") { Fields = [new("tiers", "must be numbers separated by commas, for example 1,2")] };
        }

        CatalogueVisibility? catalogue = result.GetValue<string>("--catalogue") switch
        {
            null => null,
            "all" => CatalogueVisibility.All,
            { } tags => CatalogueVisibility.Of([.. tags.Split(',', StringSplitOptions.TrimEntries)]),
        };
        return new RolePolicyChange { Tiers = tiers, PiiUnmasked = result.GetValue<bool?>("--pii-unmasked"), Catalogue = catalogue };
    }

    private static Command Policy(string name, string description, Func<IRolePolicyAdmin, string, ParseResult, CancellationToken, Task<IReadOnlyList<RolePolicyRow>>> action)
    {
        var command = new Command(name, description);
        command.SetAction((result, ct) => CliServices.RunAsync(result.InvocationConfiguration.Error, async services =>
        {
            var rows = (await action(services.GetRequiredService<IRolePolicyAdmin>(), result.GetValue<string>("--tenant") ?? "", result, ct)).Select(RolePolicyView.Of).ToList();
            var output = new TenantOutput(result.InvocationConfiguration.Output, result.GetValue<string>("--output") == "json");
            if (name == "set")
            {
                await output.WriteAsync(rows[0], [("Role", rows[0].Role), ("Tiers", string.Join(",", rows[0].Tiers)), ("PII unmasked", rows[0].PiiUnmasked),
                    ("Catalogue", Catalogue(rows[0])), ("Source", rows[0].Source)]);
            }
            else
            {
                await output.WriteRowsAsync(rows, ["Role", "Tiers", "PII unmasked", "Catalogue", "Source"], row => [row.Role, string.Join(",", row.Tiers), row.PiiUnmasked, Catalogue(row), row.Source]);
            }

            return ExitCodes.Ok;
        }));
        return command;
    }

    private static string Catalogue(RolePolicyView row) => row.CatalogueVisibility is IReadOnlyList<string> tags ? string.Join(",", tags) : "all";

    private static Command Define(string name, string description, Func<ITenantAdmin, string, ParseResult, CancellationToken, Task<IReadOnlyList<string>>> action)
    {
        var command = new Command(name, description);
        command.SetAction((result, ct) => CliServices.RunAsync(result.InvocationConfiguration.Error, async services =>
        {
            var codes = await action(services.GetRequiredService<ITenantAdmin>(), result.GetValue<string>("--tenant") ?? "", result, ct);
            await new TenantOutput(result.InvocationConfiguration.Output, result.GetValue<string>("--output") == "json")
                .WriteAsync(new { UserCodes = codes }, [("ADMIN allow-list", codes.Count == 0 ? "(empty)" : string.Join(", ", codes))]);
            return ExitCodes.Ok;
        }));
        return command;
    }

    private static Option<string> UserCode() => new("--user-code") { Description = "User code, as the app sends it in X-Colorfly-User", Required = true };
}
