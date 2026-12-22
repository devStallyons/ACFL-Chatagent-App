using System.CommandLine;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Colorfly.Agent.Migrations;
using Microsoft.Data.SqlClient;

namespace Colorfly.Agent.Cli.Commands;

/// <summary>
/// <c>db migrate</c> and <c>db status</c> (E01 §5.2, UC-OPS-05). Output never contains the connection string:
/// errors show the script or step, the SQL error number and the SQL message only. A migrate that applied scripts
/// also writes the log event <c>ops.migrated</c> to stderr (E01 §8.3).
/// </summary>
internal static class DbCommands
{
    public const string DefaultConnectionEnv = "ConnectionStrings__AgentDbMigrator";

    /// <summary>Names the person who runs the command (E01 §7.2).</summary>
    private const string ActorEnv = "COLORFLY_ADMIN";

    public static Command Create(Func<IMigrationRunner> createRunner)
    {
        var migrate = new Command("migrate", "Apply pending agent DB scripts, install Hangfire, re-apply grants")
        {
            ConnectionEnvOption(),
            new Option<bool>("--create-if-missing") { Description = "Create the database when it does not exist (dev and CI only)" },
        };
        migrate.SetAction((result, ct) => MigrateAsync(createRunner, result, ct));

        var output = new Option<string>("--output") { Description = "table or json", DefaultValueFactory = _ => "table" };
        output.AcceptOnlyFromAmong("table", "json");
        var status = new Command("status", "List agent DB scripts with their applied time (UTC) or pending")
        {
            ConnectionEnvOption(),
            output,
        };
        status.SetAction((result, ct) => StatusAsync(createRunner, result, ct));

        return new Command("db", "Agent database commands") { migrate, status };
    }

    private static Option<string> ConnectionEnvOption() => new("--connection-env")
    {
        Description = "Environment variable that holds the connection string",
        HelpName = "VAR",
        DefaultValueFactory = _ => DefaultConnectionEnv,
    };

    private static async Task<int> MigrateAsync(Func<IMigrationRunner> createRunner, ParseResult result, CancellationToken ct)
    {
        var (stdout, stderr) = (result.InvocationConfiguration.Output, result.InvocationConfiguration.Error);
        if (!TryGetConnectionString(result, stderr, out var connectionString))
        {
            return ExitCodes.ConfigMissing;
        }

        var started = Stopwatch.GetTimestamp();
        MigrationReport report;
        try
        {
            report = await createRunner().MigrateAsync(connectionString, result.GetValue<bool>("--create-if-missing"), ct);
        }
        catch (MigrationFailedException ex)
        {
            await stderr.WriteLineAsync(
                $"MIGRATION_FAILED: {ex.ScriptName}: SQL error {ex.SqlErrorNumber}: {Describe(ex.InnerException)}");
            // These scripts stay applied and the next run skips them: no later run would report them.
            await LogMigratedAsync(stderr, ex.AppliedScripts, Stopwatch.GetElapsedTime(started));
            return ExitCodes.MigrationFailed;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await stderr.WriteLineAsync($"MIGRATION_FAILED: {ex.GetType().Name}: {Describe(ex)}");
            return ExitCodes.MigrationFailed;
        }

        await LogMigratedAsync(stderr, report.AppliedScripts, report.Duration);
        if (report.AppliedScripts.Count == 0)
        {
            await stdout.WriteLineAsync($"Agent DB up to date: 0 scripts applied, {report.SkippedCount} skipped.");
        }
        else
        {
            foreach (var script in report.AppliedScripts)
            {
                await stdout.WriteLineAsync($"Applied {script}");
            }

            await stdout.WriteLineAsync($"{report.AppliedScripts.Count} scripts applied, {report.SkippedCount} skipped.");
        }

        if (report.HangfireSchema.Length > 0)
        {
            var version = report.HangfireSchemaVersion?.ToString(CultureInfo.InvariantCulture) ?? "unknown";
            await stdout.WriteLineAsync($"Hangfire schema: {report.HangfireSchema}, version {version} (installed or upgraded)");
        }

        await stdout.WriteLineAsync("Grants re-applied.");
        await stdout.WriteLineAsync(string.Create(CultureInfo.InvariantCulture, $"Duration: {report.Duration.TotalSeconds:F1} s"));
        return ExitCodes.Ok;
    }

    /// <summary>
    /// Event <c>ops.migrated</c>, only when scripts were applied: one JSON line in the compact format of the agent's
    /// own logs, on stderr so that the normal output stays the same.
    /// </summary>
    private static async Task LogMigratedAsync(TextWriter stderr, IReadOnlyList<string> scripts, TimeSpan duration)
    {
        if (scripts.Count == 0)
        {
            return;
        }

        var actor = Environment.GetEnvironmentVariable(ActorEnv);
        if (string.IsNullOrWhiteSpace(actor))
        {
            actor = Environment.UserName is { Length: > 0 } user ? user : "unknown";
        }

        await stderr.WriteLineAsync(JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["@t"] = DateTime.UtcNow,
            ["@mt"] = "Agent DB migrated by {actor} in {durationMs} ms: {scripts}",
            ["scripts"] = scripts,
            ["durationMs"] = (long)duration.TotalMilliseconds,
            ["actor"] = actor,
            ["EventId"] = new { Id = 1004, Name = "ops.migrated" },
        }));
    }

    private static async Task<int> StatusAsync(Func<IMigrationRunner> createRunner, ParseResult result, CancellationToken ct)
    {
        var (stdout, stderr) = (result.InvocationConfiguration.Output, result.InvocationConfiguration.Error);
        if (!TryGetConnectionString(result, stderr, out var connectionString))
        {
            return ExitCodes.ConfigMissing;
        }

        IReadOnlyList<ScriptStatus> scripts;
        try
        {
            scripts = await createRunner().StatusAsync(connectionString, ct);
        }
        catch (SqlException ex)
        {
            await stderr.WriteLineAsync($"NOT_READY: SQL error {ex.Number}: {ex.Message}");
            return ExitCodes.NotReady;
        }
        catch (Exception ex) when (IsFromParsing(ex))
        {
            await stderr.WriteLineAsync($"NOT_READY: {Describe(ex)}");
            return ExitCodes.NotReady;
        }

        if (result.GetValue<string>("--output") == "json")
        {
            // One JSON line (E02 §5.1 common rules): script name, applied time in UTC or null, pending.
            await stdout.WriteLineAsync(JsonSerializer.Serialize(
                scripts.Select(s => new
                {
                    Script = s.ScriptName,
                    AppliedAtUtc = s.AppliedAtUtc?.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
                    Pending = s.IsPending,
                }),
                JsonSerializerOptions.Web));
            return ExitCodes.Ok;
        }

        var width = Math.Max("Script".Length, scripts.Count == 0 ? 0 : scripts.Max(s => s.ScriptName.Length)) + 2;
        await stdout.WriteLineAsync("Script".PadRight(width) + "Applied (UTC)");
        foreach (var script in scripts)
        {
            var applied = script.AppliedAtUtc?.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture) ?? "pending";
            await stdout.WriteLineAsync(script.ScriptName.PadRight(width) + applied);
        }

        var pending = scripts.Count(s => s.IsPending);
        await stdout.WriteLineAsync($"{scripts.Count - pending} applied, {pending} pending.");
        return ExitCodes.Ok;
    }

    /// <summary>
    /// The message of an error, except for those that parsing a connection string gives: they can quote a value, for
    /// example the password when a quote or a semicolon is missing.
    /// </summary>
    private static string? Describe(Exception? ex) =>
        ex is not null && IsFromParsing(ex) ? "the connection string is not valid" : ex?.Message;

    private static bool IsFromParsing(Exception? ex) =>
        ex is ArgumentException or FormatException or OverflowException || (ex is not null && IsFromParsing(ex.InnerException));

    private static bool TryGetConnectionString(ParseResult result, TextWriter stderr, out string connectionString)
    {
        var variable = result.GetValue<string>("--connection-env") ?? DefaultConnectionEnv;
        connectionString = Environment.GetEnvironmentVariable(variable) ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(connectionString))
        {
            return true;
        }

        // Somebody may have given the connection string itself instead of the name of the variable.
        stderr.WriteLine(variable.All(c => char.IsAsciiLetterOrDigit(c) || c == '_')
            ? $"CONFIG_MISSING: environment variable {variable} is not set or empty."
            : "CONFIG_MISSING: --connection-env is not the name of an environment variable.");
        return false;
    }
}
