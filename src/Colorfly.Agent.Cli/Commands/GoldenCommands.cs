using System.CommandLine;
using System.Globalization;
using Colorfly.Agent.Eval.Golden;
using Colorfly.Agent.Infrastructure.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Colorfly.Agent.Cli.Commands;

/// <summary><c>golden ...</c>: the golden question sets in <c>eval/golden</c> (E14 §3.4).</summary>
internal static class GoldenCommands
{
    /// <summary>For everything that is wrong with a set or its source (E14 §3.5, step 8).</summary>
    public const int InvalidSet = 2;

    public static Command Create()
    {
        var validate = new Command("validate", "Check a set: format, ids, chains, drafts, reference SQL and what it is made of. Exit code 2 when something is wrong") { Folder() };
        validate.Add(new Option<string>("--identities") { Description = "Also check that this map has the user of every question", HelpName = "file" });
        validate.Add(new Option<bool>("--exploratory") { Description = "Only warn when the set is too small for a release gate" });
        validate.SetAction((result, ct) => GuardAsync(result, () => ValidateAsync(result)));

        var import = new Command("import", "Store a set in the agent database. A version never changes; importing it again does nothing") { Folder() };
        import.Add(new Option<string>("--actor") { Description = $"Who imports it, for the audit trail (or environment variable {CliServices.ActorEnv})" });
        import.SetAction((result, ct) => GuardAsync(result, () => ImportAsync(result, ct)));

        var seed = new Command("seed", "Make draft questions from the golden candidates of a question bank");
        seed.Add(new Option<string>("--from") { Description = "The question bank (JSON)", HelpName = "file", Required = true });
        seed.Add(new Option<string>("--set") { Description = "Version the drafts are for", HelpName = "setVersion", Required = true });
        seed.Add(new Option<string>("--out") { Description = "New YAML file. Git must ignore it: the questions may be confidential", HelpName = "file", Required = true });
        seed.SetAction((result, ct) => SeedAsync(result, ct));

        var output = new Option<string>("--output") { Description = "table or json", Recursive = true, DefaultValueFactory = _ => "table" };
        output.AcceptOnlyFromAmong("table", "json");
        return new Command("golden", "Golden question sets, the yardstick for the answers of the agent") { validate, import, seed, output };
    }

    /// <summary>Prints the mistakes of a set.</summary>
    public static async Task<int> WriteIssuesAsync(ParseResult result, IReadOnlyCollection<GoldenIssue> issues)
    {
        var error = result.InvocationConfiguration.Error;
        foreach (var issue in issues)
        {
            await error.WriteLineAsync($"INVALID_SET: {issue}");
        }

        return InvalidSet;
    }

    public static (string, object?)[] FieldsOf(GoldenSet set, SetStats stats) =>
    [
        ("Set", set.Version), ("Snapshot", set.SnapshotId), ("SHA-256", set.Sha256), ("Single questions", stats.Questions),
        ("Hindi or Hinglish", string.Create(CultureInfo.InvariantCulture, $"{stats.HindiOrHinglish} ({100 * stats.HindiShare:0.0} %)")),
        ("Chains", string.Create(CultureInfo.InvariantCulture, $"{stats.Chains} with {stats.ChainSteps} questions")),
        ("Ambiguous", stats.Ambiguous), ("Out of scope", stats.OutOfScope),
        ("By language", Join(stats.ByLanguage)), ("By tier", Join(stats.ByTier)), ("By role", Join(stats.ByRole)), ("By tag", Join(stats.ByTag)),
    ];

    private static async Task<int> ValidateAsync(ParseResult result)
    {
        var (set, issues) = Read(result);
        if (set is not null && result.GetValue<string>("--identities") is { } file)
        {
            var (map, wrong) = IdentityMap.Read(file, set.SnapshotId);
            issues = [.. issues, .. map?.Check(set.Questions) ?? wrong];
        }

        if (set is not null)
        {
            var stats = SetStats.Of(set.Questions);
            var shortfalls = stats.FindShortfalls();
            await OutputOf(result).WriteAsync(
                new { set.Version, set.SnapshotId, set.Sha256, Stats = stats, Issues = issues.Select(issue => issue.ToString()), Shortfalls = shortfalls },
                FieldsOf(set, stats));
            if (issues.Count == 0 && shortfalls.Count > 0)
            {
                var error = result.InvocationConfiguration.Error;
                foreach (var shortfall in shortfalls)
                {
                    await error.WriteLineAsync($"COMPOSITION: {shortfall}");
                }

                await error.WriteLineAsync("The set is too small for a release gate. It can be used for exploratory runs.");
                return result.GetValue<bool>("--exploratory") ? ExitCodes.Ok : InvalidSet;
            }
        }

        return issues.Count > 0 ? await WriteIssuesAsync(result, issues) : ExitCodes.Ok;
    }

    private static async Task<int> ImportAsync(ParseResult result, CancellationToken ct)
    {
        var (set, issues) = Read(result);
        if (set is null || issues.Count > 0)
        {
            return await WriteIssuesAsync(result, issues);
        }

        return await CliServices.RunAsync(result.InvocationConfiguration.Error, async services =>
        {
            var isNew = await services.GetRequiredService<IGoldenSetStore>().ImportAsync(set, CliServices.ActorOf(result), ct);
            var stats = SetStats.Of(set.Questions);
            await OutputOf(result).WriteAsync(
                new { set.Version, set.SnapshotId, set.Sha256, Stats = stats, Imported = isNew, Shortfalls = stats.FindShortfalls() },
                [("Result", isNew ? "imported" : "was imported before, nothing to do"), .. FieldsOf(set, stats),
                    ("For a gate", stats.FindShortfalls() is { Count: > 0 } missing ? $"too small: {string.Join(", ", missing)}" : "complete")]);
            return ExitCodes.Ok;
        });
    }

    private static async Task<int> SeedAsync(ParseResult result, CancellationToken ct)
    {
        var error = result.InvocationConfiguration.Error;
        var file = result.GetValue<string>("--out")!;
        try
        {
            var (yaml, counts) = GoldenSeeder.Seed(await File.ReadAllTextAsync(result.GetValue<string>("--from")!, ct));
            if (GoldenSeeder.FindGitProblem(file) is { } problem)
            {
                await error.WriteLineAsync($"VALIDATION_FAILED: --out: {problem}");
                return InvalidSet;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(file))!);
            await using (var stream = new FileStream(file, FileMode.CreateNew, FileAccess.Write))
            await using (var writer = new StreamWriter(stream))
            {
                await writer.WriteAsync(yaml);
            }

            await OutputOf(result).WriteAsync(
                new { Set = result.GetValue<string>("--set"), File = file, counts.Questions, counts.ByLanguage, counts.ByRole },
                [("Set", result.GetValue<string>("--set")), ("File", file), ("Drafts", counts.Questions), ("By language", Join(counts.ByLanguage)), ("By role", Join(counts.ByRole))]);
            return ExitCodes.Ok;
        }
        catch (FormatException ex)
        {
            await error.WriteLineAsync($"VALIDATION_FAILED: --from: {ex.Message}");
            return InvalidSet;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            await error.WriteLineAsync("VALIDATION_FAILED: --from cannot be read, or --out exists or cannot be written");
            return InvalidSet;
        }
    }

    /// <exception cref="InvalidOperationException">A data file of the service is missing or wrong.</exception>
    private static (GoldenSet? Set, IReadOnlyList<GoldenIssue> Issues) Read(ParseResult result) =>
        new GoldenSetValidator(CliServices.DataRoot()).Validate(result.GetValue<string>("--dir")!);

    private static async Task<int> GuardAsync(ParseResult result, Func<Task<int>> action)
    {
        try
        {
            return await action();
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains(DataFolder.Setting, StringComparison.Ordinal))
        {
            await result.InvocationConfiguration.Error.WriteLineAsync($"CONFIG_MISSING: {ex.Message}");
            return ExitCodes.ConfigMissing;
        }
    }

    private static Option<string> Folder() => new("--dir") { Description = "Folder of the set, with set.yaml", HelpName = "folder", Required = true };

    private static string Join(IReadOnlyDictionary<string, int> counts) =>
        string.Join(", ", counts.Select(count => string.Create(CultureInfo.InvariantCulture, $"{count.Key} {count.Value}")));

    private static TenantOutput OutputOf(ParseResult result) => new(result.InvocationConfiguration.Output, result.GetValue<string>("--output") == "json");
}
