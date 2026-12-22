using System.CommandLine;
using Colorfly.Agent.Core.Privacy;
using Colorfly.Agent.Core.Runs;
using Colorfly.Agent.Core.Tenancy;
using Colorfly.Agent.Core.Users;
using Colorfly.Agent.Infrastructure.Privacy;
using Microsoft.Extensions.DependencyInjection;

namespace Colorfly.Agent.Cli.Commands;

/// <summary>
/// <c>users ...</c>: who asked the agent, and who may not ask any more (E14 §3.9); the erasure of a user (E15 §5.2, named
/// <c>colorfly user erase</c> there).
/// </summary>
internal static class UserCommands
{
    public static Command Create()
    {
        var list = Define("list", "List the users seen so far", ListAsync);
        var status = new Option<string>("--status") { Description = "Only active or blocked users" };
        status.AcceptOnlyFromAmong("active", "blocked");
        list.Add(status);
        var role = new Option<string>("--role") { Description = "Only users whose last run had this role" };
        role.AcceptOnlyFromAmong([.. PortalRoles.All]);
        list.Add(role);

        var block = Define("block", "Refuse every request of a user from now on (403 USER_BLOCKED)", async (admin, tenant, result, ct) =>
        {
            await WriteAsync(result, await admin.BlockAsync(tenant, UserOf(result), result.GetValue<string>("--reason") ?? "", CliServices.ActorOf(result), ct));
            return ExitCodes.Ok;
        });
        block.Add(User());
        block.Add(new Option<string>("--reason") { Description = $"Why, 1-{ITenantUserAdmin.MaxReason} characters", Required = true });

        var unblock = Define("unblock", "Let a blocked user ask again", async (admin, tenant, result, ct) =>
        {
            await WriteAsync(result, await admin.UnblockAsync(tenant, UserOf(result), CliServices.ActorOf(result), ct));
            return ExitCodes.Ok;
        });
        unblock.Add(User());

        var erase = new Command("erase", "Erase the personal data of a user (NFR-PRIV-004); the audit trail then shows a pseudonym")
        {
            User(),
            new Option<string>("--ticket") { Description = $"The erasure request, 1-{IUserEraser.MaxTicket} characters", Required = true },
            new Option<bool>("--dry-run") { Description = "Only count the rows; nothing is changed" },
        };
        erase.SetAction((result, ct) => CliServices.RunAsync(
            result.InvocationConfiguration.Error,
            services => EraseAsync(services, result, ct),
            services => services.AddUserErasure(CliServices.Configuration())));

        var output = new Option<string>("--output") { Description = "table or json", Recursive = true, DefaultValueFactory = _ => "table" };
        output.AcceptOnlyFromAmong("table", "json");
        return new Command("users", "Users of a tenant")
        {
            list,
            block,
            unblock,
            erase,
            output,
            new Option<string>("--tenant") { Description = "Public identifier of the tenant (tn_...)", HelpName = "identifier", Recursive = true, Required = true },
            new Option<string>("--actor") { Description = $"Who makes the change, for the audit trail (or environment variable {CliServices.ActorEnv})", Recursive = true },
        };
    }

    private static Command Define(string name, string description, Func<ITenantUserAdmin, TenantContext, ParseResult, CancellationToken, Task<int>> action)
    {
        var command = new Command(name, description);
        command.SetAction((result, ct) => CliServices.RunAsync(
            result.InvocationConfiguration.Error,
            services => action(services.GetRequiredService<ITenantUserAdmin>(), CliServices.TenantOf(services, result), result, ct)));
        return command;
    }

    private static Option<string> User() => new("--user") { Description = "User code or dealer code, as the app sends it", Required = true };

    private static string UserOf(ParseResult result) => result.GetValue<string>("--user") ?? "";

    private static async Task<int> ListAsync(ITenantUserAdmin admin, TenantContext tenant, ParseResult result, CancellationToken ct)
    {
        TenantUserStatus? status = result.GetValue<string>("--status") is { } text ? Enum.Parse<TenantUserStatus>(text, ignoreCase: true) : null;
        await OutputOf(result).WriteRowsAsync(
            await admin.ListAsync(tenant, status, result.GetValue<string>("--role"), ct),
            ["User", "Last role", "Status", "Runs (30 days)", "Clients", "First seen", "Last seen", "Reason"],
            user => [user.UserId, user.LastRole, user.Status, user.Runs30Days, user.Clients, user.FirstSeenAt, user.LastSeenAt, user.BlockedReason]);
        return ExitCodes.Ok;
    }

    private static async Task<int> EraseAsync(IServiceProvider services, ParseResult result, CancellationToken ct)
    {
        var actor = CliServices.ActorOf(result);
        var tenant = CliServices.TenantOf(services, result);
        var report = await services.GetRequiredService<IUserEraser>().EraseAsync(
            tenant, UserOf(result), result.GetValue<string>("--ticket") ?? "", actor, result.GetValue<bool>("--dry-run"), ct);
        await OutputOf(result).WriteAsync(
            new { user = report.Pseudonym, report.DryRun, counts = report.Counts.ToDictionary(count => count.Key, count => count.Value) },
            [("User", report.Pseudonym), ("Dry run", report.DryRun), .. report.Counts.Select(count => (count.Key, (object?)count.Value))]);
        return ExitCodes.Ok;
    }

    private static TenantOutput OutputOf(ParseResult result) => new(result.InvocationConfiguration.Output, result.GetValue<string>("--output") == "json");

    private static Task WriteAsync(ParseResult result, TenantUser user) => OutputOf(result).WriteAsync(
        user,
        [("User", user.UserId), ("Last role", user.LastRole), ("Status", user.Status), ("Reason", user.BlockedReason), ("Blocked by", user.BlockedBy),
            ("Blocked at", user.BlockedAt), ("Last seen", user.LastSeenAt)]);
}
