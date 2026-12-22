using System.CommandLine;
using System.Globalization;
using Colorfly.Agent.Core.Delivery;
using Colorfly.Agent.Core.Tenancy;
using Colorfly.Agent.Eval;
using Colorfly.Agent.Infrastructure.Catalogues;
using Colorfly.Agent.Infrastructure.Configuration;
using Colorfly.Agent.Infrastructure.Cost;
using Colorfly.Agent.Infrastructure.Hosting;
using Colorfly.Agent.Infrastructure.Scope;
using Colorfly.Agent.Infrastructure.Tenancy;
using Colorfly.Agent.Infrastructure.Users;
using Colorfly.Agent.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Colorfly.Agent.Cli.Commands;

/// <summary>Services and errors of the commands other than <c>tenant</c> and <c>db</c>.</summary>
internal static class CliServices
{
    public const string ActorEnv = "COLORFLY_ADMIN";

    public static IConfiguration Configuration()
    {
        var configuration = new ConfigurationManager();
        configuration.AddEnvironmentVariables();
        configuration.AddSecretFiles();
        return configuration;
    }

    /// <summary>Folder with the data files of the agent.</summary>
    public static string DataRoot() => Configuration()[DataFolder.Setting] ?? DataFolder.Default;

    /// <summary>Runs an action with the services for catalogue, place names, users, usage and audit. Known errors become a line and an exit code.</summary>
    /// <param name="stderr">Where errors go.</param>
    /// <param name="action">The command.</param>
    /// <param name="more">Services of a command on top of the common ones.</param>
    public static async Task<int> RunAsync(TextWriter stderr, Func<IServiceProvider, Task<int>> action, Action<IServiceCollection>? more = null)
    {
        try
        {
            // No log provider: what the operator must know is in the result or the error.
            var configuration = Configuration();
            var collection = new ServiceCollection();
            collection
                .AddLogging()
                .AddTenantRegistry(configuration, RegistryMigrator.Migrate, _ => $"cli:{Environment.MachineName}")
                .AddTenantRuntime()
                .AddCatalogueAdministration(configuration)
                .AddScopeResolver(configuration)
                .AddUsageReports(configuration)
                .AddTenantUsers(configuration)
                .AddGoldenSets(configuration);
            more?.Invoke(collection);
            await using var services = collection.BuildServiceProvider();
            try
            {
                services.GetRequiredService<IStartupValidator>().Validate();
            }
            catch (InvalidOperationException) // its message quotes the value
            {
                await stderr.WriteLineAsync("CONFIG_MISSING: a Colorfly setting has a value of the wrong type.");
                return ExitCodes.ConfigMissing;
            }

            return await action(services);
        }
        catch (TenantAdminException ex)
        {
            return await WriteAsync(stderr, ex);
        }
        catch (TenantDbUnavailableException ex)
        {
            await stderr.WriteLineAsync($"{TenantDbUnavailableException.ErrorCode}: {ex.Reason}. Nothing was changed.");
            return ExitCodes.TestFailed;
        }
        catch (DeliveryException ex)
        {
            await stderr.WriteLineAsync($"{ex.Code}: {ex.Message}");
            return ExitCodes.ValidationFailed;
        }
        catch (OptionsValidationException ex)
        {
            await stderr.WriteLineAsync($"CONFIG_MISSING: {string.Join(' ', ex.Failures)}"); // names settings, not values
            return ExitCodes.ConfigMissing;
        }
    }

    public static async Task<int> WriteAsync(TextWriter stderr, TenantAdminException error)
    {
        foreach (var line in error.Fields.Select(field => $"{field.Field}: {field.Message}").DefaultIfEmpty(error.Message))
        {
            await stderr.WriteLineAsync($"{error.Code}: {line}");
        }

        return error.Error switch
        {
            TenantAdminError.ValidationFailed => ExitCodes.ValidationFailed,
            TenantAdminError.NotFound => ExitCodes.NotFound,
            TenantAdminError.Conflict or TenantAdminError.PreconditionFailed => ExitCodes.Conflict,
            TenantAdminError.TestFailed => ExitCodes.TestFailed,
            TenantAdminError.AuditUnavailable => ExitCodes.AuditUnavailable,
            _ => ExitCodes.RegistryUnavailable,
        };
    }

    /// <summary>Who makes a change; the OS user is recorded next to the self-declared name (DR-0098).</summary>
    public static Actor ActorOf(ParseResult result)
    {
        var name = result.GetValue<string>("--actor") ?? Environment.GetEnvironmentVariable(ActorEnv);
        return string.IsNullOrWhiteSpace(name)
            ? throw new TenantAdminException(TenantAdminError.ValidationFailed, "Nothing was changed.")
            {
                Fields = [new("--actor", string.Create(CultureInfo.InvariantCulture, $"is required (or environment variable {ActorEnv})"))],
            }
            : new(name, ActorType.Cli, Environment.UserName);
    }

    public static TenantContext TenantOf(IServiceProvider services, ParseResult result) =>
        services.GetRequiredService<TenantLoader>().Load(result.GetValue<string>("--tenant") ?? "");
}
