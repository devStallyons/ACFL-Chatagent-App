using System.CommandLine;
using Colorfly.Agent.Core.Admin;
using Colorfly.Agent.Core.Runs;
using Colorfly.Agent.Infrastructure.Admin;
using Microsoft.Extensions.DependencyInjection;

namespace Colorfly.Agent.Cli.Commands;

/// <summary>
/// <c>admin-key create|list|revoke</c> (E14 §3.1, UC-ADM-05) and <c>jobs list</c>, the CLI side of <c>GET /admin/v1/jobs</c>
/// (BR-ADM-E14-01). A key is printed once, by <c>create</c>; nothing else ever shows it.
/// </summary>
internal static class AdminCommands
{
    private const string StoreKey = "Store this key now. It cannot be shown again.";

    public static Command CreateKeys()
    {
        var create = new Command("create", "Create an admin API key and print it once");
        create.Add(new Option<string>("--name") { Description = $"Person or system the key belongs to, 1-{IAdminKeyStore.MaxName} characters", Required = true });
        create.SetAction((result, ct) => RunAsync(result, async (services, output) =>
        {
            var created = await services.GetRequiredService<IAdminKeyStore>().CreateAsync(result.GetValue<string>("--name") ?? "", CliServices.ActorOf(result), ct);
            var key = created.Key.Reveal();
            await output.WriteAsync(
                new { created.Info.KeyId, created.Info.Name, Key = key, created.Info.CreatedAt },
                [("Key id", created.Info.KeyId), ("Name", created.Info.Name), ("Key", key), ("Note", StoreKey), ("Created", created.Info.CreatedAt)]);
            return ExitCodes.Ok;
        }));

        var list = new Command("list", "List the admin keys without their secrets");
        list.SetAction((result, ct) => RunAsync(result, async (services, output) =>
        {
            await output.WriteRowsAsync(
                await services.GetRequiredService<IAdminKeyStore>().ListAsync(ct),
                ["Id", "Name", "Created", "Last used", "Revoked"],
                key => [key.KeyId, key.Name, key.CreatedAt, key.LastUsedAt, key.RevokedAt]);
            return ExitCodes.Ok;
        }));

        var revoke = new Command("revoke", "Revoke an admin key; it stops working with the next request");
        revoke.Add(new Option<string>("--id") { Description = "Key id: the 8 characters after ak_", Required = true });
        revoke.SetAction((result, ct) => RunAsync(result, async (services, output) =>
        {
            var key = await services.GetRequiredService<IAdminKeyStore>().RevokeAsync(result.GetValue<string>("--id") ?? "", CliServices.ActorOf(result), ct);
            await output.WriteAsync(key, [("Id", key.KeyId), ("Name", key.Name), ("Revoked", key.RevokedAt)]);
            return ExitCodes.Ok;
        }));

        return new Command("admin-key", "Admin API keys")
        {
            create,
            list,
            revoke,
            Output(),
            new Option<string>("--actor") { Description = $"Who makes the change, for the audit trail (or environment variable {CliServices.ActorEnv})", Recursive = true },
        };
    }

    public static Command CreateJobs()
    {
        var list = new Command("list", "List background jobs, newest first, as GET /admin/v1/jobs does");
        list.Add(new Option<string>("--queue") { Description = "Only jobs of this queue" });
        list.Add(new Option<string>("--status") { Description = $"Only jobs in this state: {string.Join(", ", IJobMonitor.States)}" });
        list.Add(new Option<int>("--page") { Description = "Page, from 1", DefaultValueFactory = _ => 1 });
        list.Add(new Option<int>("--page-size") { Description = $"Jobs per page, 1-{AdminPaging.MaxPageSize}", DefaultValueFactory = _ => AdminPaging.DefaultPageSize });
        list.SetAction((result, ct) => RunAsync(result, async (services, output) =>
        {
            var (queue, status) = (result.GetValue<string>("--queue"), result.GetValue<string>("--status"));
            var (page, size) = (result.GetValue<int>("--page"), result.GetValue<int>("--page-size"));
            var problem = JobFilters.Problem(queue, status)
                ?? (page < 1 ? ("--page", "must be from 1") : size is < 1 or > AdminPaging.MaxPageSize ? ("--page-size", "must be from 1 to 200") : null);
            if (problem is { } wrong)
            {
                await result.InvocationConfiguration.Error.WriteLineAsync($"VALIDATION_FAILED: {wrong.Item1}: {wrong.Item2}");
                return ExitCodes.ValidationFailed;
            }

            try
            {
                var jobs = await services.GetRequiredService<IJobMonitor>().ListAsync(queue, status, page, size, ct);
                await output.WriteRowsAsync(jobs.Items, ["Id", "Queue", "Job", "State", "Created", "State since"], job => [job.Id, job.Queue, job.Name, job.State, job.CreatedAt, job.StateAt]);
                return ExitCodes.Ok;
            }
            catch (RunStoreException ex)
            {
                await result.InvocationConfiguration.Error.WriteLineAsync($"AGENT_DB_UNAVAILABLE: {ex.Message}");
                return ExitCodes.RegistryUnavailable;
            }
        }));

        return new Command("jobs", "Background jobs (the Hangfire dashboard is not served, CON-027)") { list, Output() };
    }

    private static Option<string> Output()
    {
        var output = new Option<string>("--output") { Description = "table or json", Recursive = true, DefaultValueFactory = _ => "table" };
        output.AcceptOnlyFromAmong("table", "json");
        return output;
    }

    private static Task<int> RunAsync(ParseResult result, Func<IServiceProvider, TenantOutput, Task<int>> action) => CliServices.RunAsync(
        result.InvocationConfiguration.Error,
        services => action(services, new TenantOutput(result.InvocationConfiguration.Output, result.GetValue<string>("--output") == "json")),
        services => services.AddAdministration(CliServices.Configuration(), pepperRequired: false));
}
