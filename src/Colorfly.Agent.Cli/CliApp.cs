using System.CommandLine;
using System.CommandLine.Help;
using System.CommandLine.Parsing;
using Colorfly.Agent.Cli.Commands;
using Colorfly.Agent.Migrations;

namespace Colorfly.Agent.Cli;

/// <summary>Entry point of colorfly-admin, callable in process by tests.</summary>
public static class CliApp
{
    public static Task<int> InvokeAsync(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken ct) =>
        InvokeAsync(args, stdout, stderr, () => new DbUpMigrationRunner(MigrationOptions.Default), ct);

    /// <summary>For tests: the same commands with another migration runner or another standard input.</summary>
    internal static async Task<int> InvokeAsync(
        string[] args, TextWriter stdout, TextWriter stderr, Func<IMigrationRunner> createRunner, CancellationToken ct, TextReader? stdin = null)
    {
        var root = new RootCommand("Colorfly AI agent administration")
        {
            DbCommands.Create(createRunner),
            HealthCommand.Create(),
            TenantCommands.Create(stdin),
            RegistryCommands.Create(),
            CatalogueCommands.Create(),
            PromotionCommands.Create(),
            AliasCommands.Create(),
            UserCommands.Create(),
            DeliveryCommands.CreateContacts(),
            DeliveryCommands.CreateDeliveries(),
            DeliveryCommands.CreateWhatsApp(),
            ScopeCommands.Create(),
            RolePolicyCommands.Create(),
            GoldenCommands.Create(),
            EvalCommands.Create(),
            UsageCommands.CreateUsage(),
            UsageCommands.CreatePrices(),
            UsageCommands.CreateAudit(),
            VoiceCommands.Create(),
            AdminCommands.CreateKeys(),
            AdminCommands.CreateJobs(),
        };

        // Without response files: "@x" is a name like any other and must not read a file.
        var result = root.Parse(args, new ParserConfiguration { ResponseFileTokenReplacer = null });
        if (result.Errors.Count > 0)
        {
            await WriteParseErrorsAsync(result, stderr);
            return ExitCodes.ValidationFailed;
        }

        try
        {
            return await result.InvokeAsync(
                new InvocationConfiguration { Output = stdout, Error = stderr, EnableDefaultExceptionHandler = false }, ct);
        }
        catch (OperationCanceledException)
        {
            await stderr.WriteLineAsync("CANCELLED");
            return ExitCodes.ValidationFailed;
        }
        catch (Exception ex)
        {
            // Type only: the message of an unexpected error can contain anything.
            await stderr.WriteLineAsync($"UNEXPECTED_ERROR: {ex.GetType().Name}");
            return ExitCodes.ValidationFailed;
        }
    }

    /// <summary>
    /// The errors of System.CommandLine repeat what was typed, and that can be a password in the wrong place. So only
    /// the names of our own options are shown.
    /// </summary>
    private static async Task WriteParseErrorsAsync(ParseResult result, TextWriter stderr)
    {
        var options = result.Errors.Select(e => e.SymbolResult).OfType<OptionResult>().Select(o => o.Option.Name).Distinct().ToList();
        foreach (var option in options)
        {
            await stderr.WriteLineAsync($"VALIDATION_FAILED: {option}: the value is missing or not valid.");
        }

        if (options.Count == 0 || result.UnmatchedTokens.Count > 0)
        {
            await stderr.WriteLineAsync("VALIDATION_FAILED: unknown or missing command, option or argument. Add --help to see them.");
        }
    }
}
