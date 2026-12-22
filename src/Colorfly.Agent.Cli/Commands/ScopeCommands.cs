using System.CommandLine;
using Colorfly.Agent.Core.Audit;
using Colorfly.Agent.Core.Runs;
using Colorfly.Agent.Core.Scope;
using Colorfly.Agent.Core.Tenancy;
using Microsoft.Extensions.DependencyInjection;

namespace Colorfly.Agent.Cli.Commands;

/// <summary><c>scope show</c>: which rows a user may see, as the agent itself finds it out (E15 §5.2).</summary>
internal static class ScopeCommands
{
    public static Command Create()
    {
        var role = new Option<string>("--role") { Description = "Portal role, as the app sends it", Required = true };
        role.AcceptOnlyFromAmong([.. PortalRoles.All]);
        var output = new Option<string>("--output") { Description = "table or json", DefaultValueFactory = _ => "table" };
        output.AcceptOnlyFromAmong("table", "json");
        var show = new Command("show", "Show the area of a user: role, node and number of dealers")
        {
            new Option<string>("--tenant") { Description = "Public identifier of the tenant (tn_...)", HelpName = "identifier", Required = true },
            new Option<string>("--user") { Description = "User code or dealer code, as the app sends it", Required = true },
            role,
            new Option<bool>("--list") { Description = "Also list the codes of the dealers and accounts. This is written to the audit trail" },
            new Option<string>("--actor") { Description = $"Who asks for the list (or environment variable {CliServices.ActorEnv})" },
            output,
        };
        show.SetAction((result, ct) => CliServices.RunAsync(result.InvocationConfiguration.Error, services => ShowAsync(services, result, ct)));
        return new Command("scope", "Row scope of the users") { show };
    }

    private static async Task<int> ShowAsync(IServiceProvider services, ParseResult result, CancellationToken ct)
    {
        var withCodes = result.GetValue<bool>("--list");
        var actor = withCodes ? CliServices.ActorOf(result) : null;
        var tenant = CliServices.TenantOf(services, result);
        var user = result.GetValue<string>("--user") is { Length: > 0 } code
            ? code
            : throw new TenantAdminException(TenantAdminError.ValidationFailed, "Nothing was read.") { Fields = [new("--user", "must not be empty")] };

        var resolved = await services.GetRequiredService<IScopeResolver>()
            .ResolveAsync(tenant, user, result.GetValue<string>("--role")!, bypassCache: true, ct);
        if (resolved.Scope is not { } scope)
        {
            await result.InvocationConfiguration.Error.WriteLineAsync($"{RunErrorCodes.NameOf(RunErrorCode.ScopeUnresolved)}: {resolved.Reason}. The agent answers nothing for this user and role.");
            return ExitCodes.Conflict;
        }

        if (actor is not null)
        {
            await AuditAsync(services, tenant, scope, actor);
        }

        var view = ScopeView.Of(scope, withCodes);
        await new TenantOutput(result.InvocationConfiguration.Output, result.GetValue<string>("--output") == "json").WriteAsync(
            view,
            [
                ("User", view.User), ("Role", view.Role), ("Area", view.Node), ("All rows", view.AllRows), ("Dealers", view.Dealers),
                ("MDD accounts", view.Accounts), ("Dealers for accessories", view.AccessoryDealers), ("Fingerprint", view.Fingerprint),
                ("Dealer codes", Line(view.DealerCodes)), ("Account codes", Line(view.AccountCodes)), ("Accessory codes", Line(view.AccessoryDealerCodes)),
            ]);
        return ExitCodes.Ok;
    }

    private static string? Line(IReadOnlyList<string>? codes) => codes is { Count: > 0 } ? string.Join(", ", codes) : null;

    /// <summary>Before the codes are shown: without the audit event they are not.</summary>
    private static async Task AuditAsync(IServiceProvider services, TenantContext tenant, HierarchyScope scope, Actor actor)
    {
        try
        {
            await services.GetRequiredService<IAuditLog>().WriteEventAsync(
                new("security.scope_listed", actor.Name, AuditOutcome.Succeeded)
                {
                    TenantId = tenant.TenantId,
                    Payload = new Dictionary<string, object?>
                    {
                        ["actorType"] = "cli",
                        ["osUser"] = actor.OsUser,
                        ["userCode"] = scope.UserCode,
                        ["role"] = scope.Role,
                        ["fingerprint"] = scope.Fingerprint,
                    },
                },
                CancellationToken.None);
        }
        catch (AuditWriteException ex)
        {
            throw new TenantAdminException(TenantAdminError.AuditUnavailable, ex.Message);
        }
    }

    /// <summary>The numbers are null for all rows, the codes without <c>--list</c>.</summary>
    private sealed record ScopeView(string User, string Role, string Node, bool AllRows, int? Dealers, int? Accounts, int? AccessoryDealers, string Fingerprint)
    {
        public IReadOnlyList<string>? DealerCodes { get; private init; }

        public IReadOnlyList<string>? AccountCodes { get; private init; }

        public IReadOnlyList<string>? AccessoryDealerCodes { get; private init; }

        public static ScopeView Of(HierarchyScope scope, bool withCodes)
        {
            var listed = withCodes && !scope.All;
            return new(
                scope.UserCode,
                scope.Role,
                scope.Node,
                scope.All,
                scope.All ? null : scope.DealerCodes.Count,
                scope.All ? null : scope.MddCodes.Count,
                scope.All ? null : scope.AccessoryDealerCodes.Count,
                scope.Fingerprint)
            {
                DealerCodes = listed ? scope.DealerCodes : null,
                AccountCodes = listed ? scope.MddCodes : null,
                AccessoryDealerCodes = listed ? scope.AccessoryDealerCodes : null,
            };
        }
    }
}
