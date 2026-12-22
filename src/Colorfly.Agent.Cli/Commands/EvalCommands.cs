using System.CommandLine;
using System.Globalization;
using System.Text.Json;
using Colorfly.Agent.Core.Tenancy;
using Colorfly.Agent.Eval;
using Colorfly.Agent.Eval.Golden;
using Colorfly.Agent.Eval.Running;
using Colorfly.Agent.Eval.Scoring;
using Colorfly.Agent.Infrastructure.AgentLoop;
using Colorfly.Agent.Infrastructure.Hosting;
using Colorfly.Agent.Infrastructure.Tenancy;
using Colorfly.Agent.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Colorfly.Agent.Cli.Commands;

/// <summary>
/// <c>eval ...</c>: asks the agent the questions of a golden set (E14 §3.5). A real run costs money, so it needs a limit
/// in USD and never starts by itself.
/// </summary>
internal static class EvalCommands
{
    // E14 §3.5, step 8.
    private const int Passed = 0;
    private const int Blocked = 1;
    private const int Invalid = GoldenCommands.InvalidSet;
    private const int Failed = 3;

    private const string MaxCost = "--max-cost-usd";

    public static Command Create()
    {
        var run = new Command("run", "Ask the agent the questions of a set and score the answers. Exit code 0 passed or no gate, 1 blocked, 2 invalid, 3 error")
        {
            new Option<string>("--set") { Description = "Version of an imported set", HelpName = "setVersion" },
            new Option<string>("--dir") { Description = "With --dry-run: the folder of a set, imported or not", HelpName = "folder" },
            new Option<string>("--tenant") { Description = "Public identifier of the evaluation tenant (tn_...)", HelpName = "identifier", Required = true },
            new Option<bool>("--dry-run") { Description = "Run every reference query, count the questions and estimate the cost. Never calls the model" },
            new Option<decimal?>(MaxCost) { Description = "Required for a real run: no new question is started once the run has cost so much", HelpName = "usd" },
            new Option<int?>("--repetitions") { Description = "1 to 5; without it 1, or 3 for a gate", HelpName = "n" },
            new Option<string>("--tags") { Description = "Only questions with one of these tags, separated by commas" },
            new Option<string>("--ids") { Description = "Only these questions or chains, separated by commas" },
            new Option<int?>("--limit") { Description = "Only the first n questions", HelpName = "n" },
            new Option<bool>("--gate") { Description = "Decide about a release. Needs the full set" },
            new Option<string>("--baseline") { Description = "accepted, none or the id of a run", DefaultValueFactory = _ => EvalRunRequest.AcceptedBaseline },
            new Option<string>("--identities") { Description = "Who the users of the questions are; without it eval/identities.<snapshotId>.yaml", HelpName = "file" },
            new Option<bool>("--allow-snapshot-mismatch") { Description = "Run although the tenant has other data than the set was made for" },
            new Option<string>("--out") { Description = "Folder for the reports. Git must ignore it", HelpName = "folder" },
            new Option<string>("--stand-in") { Description = "Development only: a script plays the model. Tries out the evaluation, not the agent", HelpName = "file" },
            Actor(),
        };
        run.SetAction(RunAsync);

        var accept = new Command("accept", "Make a run that passed the gate the baseline of its set")
        {
            new Option<Guid>("--run") { Description = "Id of the run", HelpName = "evalRunId", Required = true }, Actor(),
        };
        accept.SetAction((result, ct) => CliServices.RunAsync(result.InvocationConfiguration.Error, async services =>
        {
            var row = await services.GetRequiredService<IEvalRunStore>().AcceptAsync(result.GetValue<Guid>("--run"), CliServices.ActorOf(result), ct);
            await OutputOf(result).WriteAsync(row, FieldsOf(row));
            return ExitCodes.Ok;
        }));

        var list = new Command("list", "List the newest runs")
        {
            new Option<string>("--tenant") { Description = "Only runs of this tenant", HelpName = "identifier" },
            new Option<int>("--limit") { Description = "At most so many", DefaultValueFactory = _ => 20 },
        };
        list.SetAction((result, ct) => CliServices.RunAsync(result.InvocationConfiguration.Error, async services =>
        {
            Guid? tenant = result.GetValue<string>("--tenant") is null ? null : CliServices.TenantOf(services, result).TenantId;
            var rows = await services.GetRequiredService<IEvalRunStore>().ListAsync(tenant, Math.Clamp(result.GetValue<int>("--limit"), 1, 500), ct);
            await OutputOf(result).WriteRowsAsync(
                rows,
                ["Run", "Set", "Model", "Status", "Gate", "Repetitions", "USD", "Started", "By", "Baseline"],
                row => [row.EvalRunId, row.SetVersion, row.Model, row.StopReason is { } stop ? $"{row.Status} ({stop})" : row.Status, row.GateResult, row.Repetitions,
                    row.CostUsd, row.StartedAt, row.StartedBy, row.IsBaseline ? "yes" : row.AcceptedAt is null ? "" : "earlier"]);
            return ExitCodes.Ok;
        }));

        var show = new Command("show", "Show a run and its failed questions") { new Option<Guid>("--run") { Description = "Id of the run", HelpName = "evalRunId", Required = true } };
        show.SetAction((result, ct) => CliServices.RunAsync(result.InvocationConfiguration.Error, async services =>
        {
            var store = services.GetRequiredService<IEvalRunStore>();
            var row = await store.GetAsync(result.GetValue<Guid>("--run"), ct)
                ?? throw new TenantAdminException(TenantAdminError.NotFound, "There is no evaluation with this id.");
            var answers = await store.GetAnswersAsync(row.EvalRunId, ct);
            if (result.GetValue<string>("--output") == "json")
            {
                using var metrics = JsonDocument.Parse(row.MetricsJson ?? "{}");
                await OutputOf(result).WriteAsync(new { Run = row with { MetricsJson = null }, Details = metrics.RootElement, Answers = answers }, []);
                return ExitCodes.Ok;
            }

            await OutputOf(result).WriteAsync(row, FieldsOf(row));
            await OutputOf(result).WriteRowsAsync(
                answers.Where(answer => !answer.Passed).ToList(),
                ["Failed", "Repetition", "Outcome", "Reason", "Difference", "Run"],
                answer => [answer.QuestionId, answer.Repetition, answer.ErrorCode ?? answer.Outcome, answer.FailureReason, answer.Difference, answer.RunId]);
            return ExitCodes.Ok;
        }));

        var output = new Option<string>("--output") { Description = "table or json", Recursive = true, DefaultValueFactory = _ => "table" };
        output.AcceptOnlyFromAmong("table", "json");
        return new Command("eval", "Evaluation of the answers of the agent with a golden set") { run, accept, list, show, output };
    }

    private static async Task<int> RunAsync(ParseResult result, CancellationToken ct)
    {
        var error = result.InvocationConfiguration.Error;
        try
        {
            return await RunCheckedAsync(result, error, ct);
        }
        catch (TenantAdminException ex)
        {
            await CliServices.WriteAsync(error, ex);
            return ex.Error is TenantAdminError.ValidationFailed or TenantAdminError.NotFound or TenantAdminError.Conflict ? Invalid : Failed;
        }
        catch (OptionsValidationException ex)
        {
            await error.WriteLineAsync($"CONFIG_MISSING: {string.Join(' ', ex.Failures)}");
            return Failed;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await error.WriteLineAsync("INTERNAL: the reports cannot be written. The run is stored, see eval show.");
            return Failed;
        }
        catch (OperationCanceledException)
        {
            await error.WriteLineAsync("Cancelled.");
            return Failed;
        }
        catch (InvalidOperationException ex)
        {
            await error.WriteLineAsync($"CONFIG_MISSING: {ex.Message}"); // a data file or setting; names it without its value
            return Failed;
        }
    }

    private static async Task<int> RunCheckedAsync(ParseResult result, TextWriter error, CancellationToken ct)
    {
        var configuration = CliServices.Configuration();
        var environment = new CliEnvironment();
        var dryRun = result.GetValue<bool>("--dry-run");
        var standIn = result.GetValue<string>("--stand-in");
        var model = dryRun ? EvalModel.None : standIn is null ? EvalModel.Real : EvalModel.StandIn(standIn);
        Check(!(dryRun && standIn is not null), "--stand-in", "does nothing in a dry run");
        Check(standIn is null || environment.IsDevelopment(), "--stand-in", "is only for Development");
        Check(dryRun || result.GetValue<string>("--dir") is null, "--dir", "only works with --dry-run; import the set and use --set");
        Check(result.GetValue<string>("--dir") is null != result.GetValue<string>("--set") is null, "--set", "is required; a dry run can have --dir in its place");
        Check(dryRun || result.GetValue<decimal?>(MaxCost) is > 0, MaxCost, "is required for a run that asks the model. See what it would cost with --dry-run first");
        if (model.CallsModel && string.IsNullOrWhiteSpace(configuration[AgentCoreExtensions.ApiKeySetting]))
        {
            await error.WriteLineAsync($"CONFIG_MISSING: {AgentCoreExtensions.ApiKeySetting} is not set, so the agent cannot answer.");
            return Failed;
        }

        var folder = ReportFolder(result, configuration, environment);
        Check(dryRun || GoldenSeeder.FindGitProblem(Path.Combine(folder, "eval-report.md")) is null, "--out", "git does not ignore this folder, and the reports can be confidential");

        var actor = CliServices.ActorOf(result);
        var instance = $"eval:{Environment.ProcessId}:{Guid.NewGuid():N}";
        await using var services = BuildServices(configuration, environment, instance, model);
        services.GetRequiredService<IStartupValidator>().Validate();

        var set = await ReadSetAsync(result, services, error, ct);
        if (set is null)
        {
            return Invalid;
        }

        var settings = services.GetRequiredService<IOptions<EvalOptions>>().Value;
        var gate = result.GetValue<bool>("--gate");
        var repetitions = result.GetValue<int?>("--repetitions") ?? (gate ? settings.GateRepetitions : settings.DefaultRepetitions);
        Check(repetitions is >= 1 and <= 5, "--repetitions", "must be between 1 and 5");
        Check(result.GetValue<int?>("--limit") is null or > 0, "--limit", "must be more than 0");
        var map = Path.GetFullPath(result.GetValue<string>("--identities") ?? Path.Combine(CliServices.DataRoot(), "eval", IdentityMap.FileNameOf(set.SnapshotId)));
        var (identities, issues) = IdentityMap.Read(map, set.SnapshotId);
        issues = identities?.Check(set.Questions) ?? issues;
        if (issues.Count > 0)
        {
            return await GoldenCommands.WriteIssuesAsync(result, issues);
        }

        var request = new EvalRunRequest(set, CliServices.TenantOf(services, result), identities!, actor)
        {
            Repetitions = repetitions,
            Filter = new() { Tags = ListOf("--tags"), Ids = ListOf("--ids"), Limit = result.GetValue<int?>("--limit") },
            Gate = gate,
            AllowSnapshotMismatch = result.GetValue<bool>("--allow-snapshot-mismatch"),
            Baseline = result.GetValue<string>("--baseline")!,
            MaxCostUsd = result.GetValue<decimal?>(MaxCost) ?? 0,
        };
        if (!await services.LoadPriceAsync(ct) && !dryRun)
        {
            await error.WriteLineAsync("CONFIG_MISSING: the model has no price in the agent database, so the cost limit cannot work. Start the service once.");
            return Failed;
        }

        var runner = services.GetRequiredService<IEvalRunner>();
        var progress = new LineProgress(error);
        if (dryRun)
        {
            return await PreviewAsync(result, error, runner, request, progress, ct);
        }

        if (standIn is not null)
        {
            await error.WriteLineAsync(EvalReport.StandInWarning);
        }

        var run = await runner.RunAsync(request, progress, ct);
        var files = await EvalReport.WriteAsync(run, folder, CancellationToken.None);
        await WriteResultAsync(result, error, run, files);
        return run switch
        {
            { Status: EvalRunStatus.Invalid } => Invalid,
            { GateResult: GateResult.Blocked } => Blocked,
            { Status: EvalRunStatus.Completed } => Passed,
            _ => Failed,
        };

        string[] ListOf(string option) =>
            result.GetValue<string>(option)?.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries) ?? [];
    }

    private static ServiceProvider BuildServices(IConfiguration configuration, CliEnvironment environment, string instance, EvalModel model)
    {
        try
        {
            return new ServiceCollection()
                .AddLogging()
                .AddTenantRegistry(configuration, RegistryMigrator.Migrate, _ => instance)
                .AddEvaluation(configuration, environment, BuildInfoProvider.FromAssembly(typeof(EvalCommands).Assembly), instance, model)
                .BuildServiceProvider();
        }
        catch (FormatException ex)
        {
            throw Wrong("--stand-in", ex.Message);
        }
    }

    private static async Task<GoldenSet?> ReadSetAsync(ParseResult result, IServiceProvider services, TextWriter error, CancellationToken ct)
    {
        if (result.GetValue<string>("--dir") is { } folder)
        {
            var (set, issues) = new GoldenSetValidator(CliServices.DataRoot()).Validate(folder);
            if (issues.Count == 0)
            {
                return set;
            }

            await GoldenCommands.WriteIssuesAsync(result, issues);
            return null;
        }

        var version = result.GetValue<string>("--set")!;
        var stored = await services.GetRequiredService<IGoldenSetStore>().GetAsync(version, ct);
        if (stored is null)
        {
            await error.WriteLineAsync("NOT_FOUND: there is no imported set of this version. Use golden import first.");
        }

        return stored;
    }

    private static async Task<int> PreviewAsync(
        ParseResult result, TextWriter error, IEvalRunner runner, EvalRunRequest request, IProgress<EvalProgress> progress, CancellationToken ct)
    {
        var preview = await runner.PreviewAsync(request, progress, ct);
        var stats = SetStats.Of(request.Set.Questions);
        var shortfalls = stats.FindShortfalls();
        var wrong = preview.References.Count(reference => reference.Problem is not null);
        var cost = preview.Cost;
        var output = OutputOf(result);
        if (result.GetValue<string>("--output") == "json")
        {
            await output.WriteAsync(new { request.Set.Version, Stats = stats, Shortfalls = shortfalls, Preview = preview, EstimateUsd = preview.ModelQuestions * cost.AverageUsd, HighUsd = preview.ModelQuestions * cost.HighUsd }, []);
        }
        else
        {
            await output.WriteRowsAsync(
                preview.References,
                ["Question", "Reference", "Rows", "Columns", "ms", "Problem"],
                reference => [reference.QuestionId, reference.Kind, reference.Rows, string.Join(", ", reference.Columns), reference.Milliseconds,
                    reference.Problem ?? (reference.Rows == 0 ? "no rows: is that meant?" : "")]);
            await result.InvocationConfiguration.Output.WriteLineAsync();
            await output.WriteAsync(request, [
                .. GoldenCommands.FieldsOf(request.Set, stats),
                ("For a gate", shortfalls.Count == 0 ? "complete" : $"too small, a run can only be exploratory: {string.Join(", ", shortfalls)}"),
                ("References", Text($"{preview.References.Count - wrong} of {preview.References.Count} give a result")),
                ("Model was asked", "never, this was a dry run"),
                ("A real run asks", Text($"{preview.ModelQuestions} questions ({preview.Questions} x {preview.Repetitions})")),
                ("Estimated cost", Text($"{preview.ModelQuestions * cost.AverageUsd:0.00} USD, up to {preview.ModelQuestions * cost.HighUsd:0.00} USD")),
                ("Based on", cost.Runs == 0 ? "planning figures, there is no real run yet" : Text($"{cost.Runs} questions asked so far: {cost.AverageUsd:0.000} USD on average, 90 % below {cost.HighUsd:0.000} USD")),
            ]);
        }

        if (wrong > 0)
        {
            await error.WriteLineAsync(Text($"INVALID_SET: {wrong} references give no result to compare with."));
        }

        return wrong > 0 ? Invalid : Passed;
    }

    private static async Task WriteResultAsync(ParseResult result, TextWriter error, EvalRunResult run, IReadOnlyList<string> files)
    {
        await OutputOf(result).WriteAsync(
            new { run.EvalRunId, run.Status, run.StopReason, run.GateResult, run.Problems, run.Versions, run.Metrics, run.Decision, run.Baseline, run.NotReached, Files = files },
            [
                ("Run", run.EvalRunId), ("Model", run.IsStandIn ? "stand-in (no real result)" : run.Versions.Model),
                ("Status", run.StopReason is { } stop ? $"{run.Status} ({stop})" : run.Status), ("Gate", run.GateResult),
                .. run.Problems.Select(problem => ("Problem", (object?)problem)),
                ("Not asked", run.NotReached == 0 ? null : run.NotReached),
                .. EvalReport.Summary(run).Select(line => (line.Name, (object?)line.Value)),
                ("Regressions", run.Baseline.BaselineRunId is null ? "no baseline, not checked" : run.Baseline.Regressions.Count == 0 ? "none" : string.Join(", ", run.Baseline.Regressions)),
                ("Report", files[0]),
            ]);
        if (run.Gate || run.Metrics is null)
        {
            foreach (var check in run.Decision?.Checks.Where(check => !check.Met) ?? [])
            {
                await error.WriteLineAsync($"GATE: {check.Name}: {check.Actual}, must be {check.Required}");
            }
        }

        if (run.IsStandIn)
        {
            await error.WriteLineAsync(EvalReport.StandInWarning);
        }
    }

    private static (string, object?)[] FieldsOf(EvalRunRow row) =>
    [
        ("Run", row.EvalRunId), ("Set", row.SetVersion), ("Model", row.Model == EvalVersions.StandIn ? "stand-in (no real result)" : row.Model),
        ("Status", row.StopReason is { } stop ? $"{row.Status} ({stop})" : row.Status), ("Gate", row.GateResult), ("Repetitions", row.Repetitions), ("Part of the set", row.FilterJson),
        ("Cost", Text($"{row.CostUsd:0.0000} USD, limit {row.MaxCostUsd:0.00} USD")), ("Started", row.StartedAt), ("By", row.StartedBy), ("Finished", row.FinishedAt),
        ("Compared with", row.BaselineRunId), ("Accepted", row.AcceptedAt), ("Accepted by", row.AcceptedBy), ("Baseline", row.IsBaseline ? "yes" : null),
    ];

    /// <summary>In Development a folder that git ignores, elsewhere the volume for administration.</summary>
    private static string ReportFolder(ParseResult result, IConfiguration configuration, CliEnvironment environment) => Path.GetFullPath(
        result.GetValue<string>("--out")
        ?? configuration[$"{EvalOptions.Section}:{nameof(EvalOptions.ReportDir)}"]
        ?? (environment.IsDevelopment() ? Path.Combine(CliServices.DataRoot(), ".local", "eval-reports") : "/data/reports"));

    private static void Check(bool isRight, string option, string message)
    {
        if (!isRight)
        {
            throw Wrong(option, message);
        }
    }

    private static TenantAdminException Wrong(string option, string message) =>
        new(TenantAdminError.ValidationFailed, "Nothing was asked.") { Fields = [new(option, message)] };

    private static Option<string> Actor() => new("--actor") { Description = $"Who does it, for the audit trail (or environment variable {CliServices.ActorEnv})" };

    private static TenantOutput OutputOf(ParseResult result) => new(result.InvocationConfiguration.Output, result.GetValue<string>("--output") == "json");

    private static string Text(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);

    /// <summary>One line at a time, in the order of the reports.</summary>
    private sealed class LineProgress(TextWriter writer) : IProgress<EvalProgress>
    {
        private readonly Lock gate = new();

        public void Report(EvalProgress value)
        {
            lock (gate)
            {
                writer.WriteLine(value.Text);
            }
        }
    }

    private sealed class CliEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } =
            Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT") ?? Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT") ?? Environments.Production;

        public string ApplicationName { get; set; } = "colorfly-admin";

        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;

        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
