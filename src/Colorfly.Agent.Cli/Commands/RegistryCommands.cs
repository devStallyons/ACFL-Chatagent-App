using System.CommandLine;
using Colorfly.Agent.Core.Tenancy;
using Microsoft.Extensions.DependencyInjection;

namespace Colorfly.Agent.Cli.Commands;

/// <summary><c>registry backup</c> (E02 §5.2, UC-TEN-06, FR-TEN-017): prints path, size and SHA-256 of the copy.</summary>
internal static class RegistryCommands
{
    public static Command Create()
    {
        var backup = new Command("backup", "Copy the registry file into a new file of mode 0600; the key ring is backed up on its own")
        {
            new Option<string>("--out")
            {
                Description = "A folder (tenants-<UTC time>.db is created in it) or a new file; default Colorfly:Registry:BackupFolder",
                HelpName = "dir or file",
            },
        };
        backup.SetAction((result, ct) => CliServices.RunAsync(result.InvocationConfiguration.Error, async services =>
        {
            var copy = await services.GetRequiredService<IRegistryBackup>().BackupAsync(result.GetValue<string>("--out"), CliServices.ActorOf(result), ct);
            await new TenantOutput(result.InvocationConfiguration.Output, result.GetValue<string>("--output") == "json").WriteAsync(
                copy,
                [("Path", copy.Path), ("Size", $"{copy.SizeBytes} bytes"), ("SHA-256", copy.Sha256)]);
            return ExitCodes.Ok;
        }));

        var output = new Option<string>("--output") { Description = "table or json", Recursive = true, DefaultValueFactory = _ => "table" };
        output.AcceptOnlyFromAmong("table", "json");
        return new Command("registry", "Commands for the registry file as a whole")
        {
            backup,
            output,
            new Option<string>("--actor") { Description = $"Who runs the command, for the audit trail (or environment variable {CliServices.ActorEnv})", Recursive = true },
        };
    }
}
