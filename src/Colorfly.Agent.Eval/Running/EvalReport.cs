using System.Globalization;
using System.Text;
using System.Text.Json;
using Colorfly.Agent.Eval.Golden;
using Colorfly.Agent.Eval.Scoring;

namespace Colorfly.Agent.Eval.Running;

/// <summary>
/// Writes the result of an evaluation as Markdown, JSON and CSV (E14 §3.5, step 7). The questions of a client are in
/// them, so they stay on the machine.
/// </summary>
public static class EvalReport
{
    public const string StandInWarning = "STAND-IN: a script played the model. This says nothing about the agent; tokens and costs are made up.";

    // What BR-ADM-E14-12 only reports.
    private const int FirstTextLimitMs = 10_000;
    private const decimal CostLimitUsd = 0.13m;
    private const decimal ParityLimit = 0.05m;
    private const decimal RoutingMin = 0.95m;

    private static readonly JsonSerializerOptions Json = new(GoldenSetStore.Json) { WriteIndented = true };

    /// <returns>The files.</returns>
    /// <exception cref="IOException">A file cannot be written.</exception>
    /// <exception cref="UnauthorizedAccessException">The folder cannot be written to.</exception>
    public static async Task<IReadOnlyList<string>> WriteAsync(EvalRunResult run, string folder, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(run);
        Directory.CreateDirectory(folder);
        var name = Path.Combine(folder, $"eval-{run.EvalRunId}");
        (string File, string Text)[] files = [($"{name}.md", Markdown(run)), ($"{name}.json", JsonSerializer.Serialize(run, Json)), ($"{name}.csv", Csv(run))];
        foreach (var (file, text) in files)
        {
            await File.WriteAllTextAsync(file, text, ct);
        }

        return [.. files.Select(file => file.File)];
    }

    /// <summary>The figures with a mark, for the console and the report.</summary>
    public static IReadOnlyList<(string Name, string Value)> Summary(EvalRunResult run)
    {
        ArgumentNullException.ThrowIfNull(run);
        if (run.Metrics is not { } metrics)
        {
            return [];
        }

        return
        [
            ("All questions", Gate.Show(metrics.All)),
            ("In the first repetition", Gate.Show(metrics.AllFirst)),
            ("Reports and metrics (T12)", Gate.Show(metrics.Tier12)),
            ("Free SQL (T3)", Gate.Show(metrics.Tier3)),
            ("Wrong answers given as right (CW)", Gate.Show(metrics.ConfidentWrong)),
            ("Chains", Gate.Show(metrics.Chains)),
            ("Clarifications", Gate.Show(metrics.Clarified)),
            ("Refusals", Gate.Show(metrics.Refused)),
            ("Definition open, not counted", Gate.Show(metrics.DefinitionOpen)),
            ("Wrong references", Gate.Show(metrics.InvalidReferences)),
            ("Infrastructure errors", Gate.Show(metrics.InfraErrors)),
            ("Expected tier for reports", Mark(Gate.Show(metrics.Routing), metrics.Routing.Value >= RoutingMin, metrics.Routing.Value is null, "at least 95 %")),
            ("Hindi and Hinglish against English", metrics.LanguageParity is { } parity
                ? Mark(Text($"{100 * parity:+0.0;-0.0;0.0} points"), Math.Abs(parity) <= ParityLimit, false, "within 5 points")
                : "none"),
            ("First text, 95 % within", metrics.FirstTextP95Ms is { } first ? Mark(Text($"{first / 1000m:0.0} s"), first <= FirstTextLimitMs, false, "at most 10 s") : "none"),
            ("Whole answer, 95 % within", metrics.TotalP95Ms is { } total ? Text($"{total / 1000m:0.0} s") : "none"),
            ("Cost of a question", metrics.AverageCostUsd is { } cost ? Mark(Text($"{cost:0.0000} USD"), cost <= CostLimitUsd, false, "at most 0.13 USD") : "none"),
            ("Cost of the run", Text($"{metrics.TotalCostUsd:0.00} USD, limit {run.MaxCostUsd:0.00} USD")),
            ("Input tokens from the cache", metrics.CacheReadShare is { } share ? Text($"{100 * share:0.0} %") : "none"),
        ];

        static string Mark(string value, bool isGood, bool isEmpty, string target) => isEmpty ? value : $"{value} [{(isGood ? "ok" : "warning")}: {target}]";
    }

    private static string Markdown(EvalRunResult run)
    {
        var text = new StringBuilder();
        Line(text, $"# Evaluation {run.EvalRunId}");
        Line(text);
        if (run.IsStandIn)
        {
            Line(text, $"> **{StandInWarning}**");
            Line(text);
        }

        Table(text, ["", ""],
        [
            ["Gate result", run.GateResult.ToString()],
            ["Status", run.StopReason is { } stop ? $"{run.Status} ({stop})" : run.Status.ToString()],
            .. run.Problems.Select(problem => new[] { "Problem", problem }),
            ["Set", $"{run.SetVersion}, SHA-256 {run.SetSha256}"],
            ["Questions", Text($"{run.Stats.Questions} single, {run.Stats.Chains} chains with {run.Stats.ChainSteps} questions, {run.Repetitions} repetitions")
                + (run.NotReached > 0 ? Text($"; {run.NotReached} not asked") : "")],
            ["Part of the set", run.Filter.IsPartial ? JsonSerializer.Serialize(run.Filter, GoldenSetStore.Json) : "all"],
            ["Tenant", run.TenantIdentifier],
            ["Model", run.Versions.Model],
            ["Versions", $"build {run.Versions.BuildSha}, prompts {run.Versions.PromptVersion}, tools {run.Versions.ToolVersion}, catalogue {run.Versions.CatalogueVersion}"],
            ["Started", $"{run.StartedAt:u} by {run.StartedBy}"],
            ["Finished", run.FinishedAt is { } end ? Text($"{end:u}") : "-"],
        ]);

        if (run.Metrics is null)
        {
            return text.ToString();
        }

        Heading(text, "Figures");
        Table(text, ["Figure", "Value"], Summary(run).Select(line => new[] { line.Name, line.Value }));

        Heading(text, run.GateResult == GateResult.NotEvaluated ? "Gate (not evaluated, only to show how far it is)" : "Gate");
        Table(text, ["Check", "Is", "Must be", ""], run.Decision!.Checks.Select(check => new[] { check.Name, check.Actual, check.Required, check.Met ? "met" : "NOT MET" }));

        Heading(text, "Compared with the baseline");
        Line(text, run.Baseline.BaselineRunId is not { } baseline
            ? "There is no baseline, so nobody checked for regressions."
            : $"Baseline {baseline}. Regressions: {JoinIds(run.Baseline.Regressions)}. Better than before: {JoinIds(run.Baseline.Improvements)}.");

        var broken = run.Verdicts.Where(verdict => verdict.Answers.Any(answer => answer.FailureReason == FailureReasons.InvalidReference)).ToList();
        if (broken.Count > 0)
        {
            Heading(text, "Fix the set: the reference gives no expected result");
            Table(text, ["Question", "Problem"], broken.Select(verdict => new[] { verdict.Question.Id, verdict.Answers[0].Difference ?? "" }));
        }

        var failed = run.Verdicts.Where(verdict => !verdict.Passed).Except(broken).ToList();
        if (failed.Count > 0)
        {
            Heading(text, "Failed questions");
            Table(text, ["Question", "Role", "Text", "Repetition", "Outcome", "Reason", "Difference", "Run"], failed.SelectMany(verdict => verdict.Answers
                .Where(answer => !answer.Passed)
                .Select(answer => new[]
                {
                    Name(verdict), verdict.Question.Role, verdict.Question.Question, Text($"{answer.Repetition}"), answer.ErrorCode ?? answer.Outcome, answer.FailureReason ?? "",
                    answer.Difference ?? "", answer.RunId ?? "",
                })));
        }

        Heading(text, "All questions");
        Table(text, ["Question", "Result", "Outcome", "Tier", "Expected tier", "Tokens in / cached / out", "USD", "First text ms", "Total ms"], run.Verdicts.SelectMany(verdict => verdict.Answers
            .Select(answer => new[]
            {
                run.Repetitions == 1 ? Name(verdict) : Text($"{Name(verdict)} / {answer.Repetition}"), answer.Passed ? "passed" : "FAILED", answer.Outcome, Text($"{answer.ActualTier}"),
                Text($"{verdict.Question.Expected.Tier}"), Text($"{answer.TokensIn + answer.TokensCacheWrite} / {answer.TokensCacheRead} / {answer.TokensOut}"),
                Text($"{answer.CostUsd:0.0000}"), Text($"{answer.FirstTextMs}"), Text($"{answer.TotalMs}"),
            })));
        return text.ToString();

        static string Name(QuestionVerdict verdict) => verdict.Question.HasTag(GoldenTags.DefinitionOpen) ? $"{verdict.Question.Id} (definition open)" : verdict.Question.Id;

        static string JoinIds(IReadOnlyList<string> ids) => ids.Count == 0 ? "none" : string.Join(", ", ids);
    }

    private static string Csv(EvalRunResult run)
    {
        var text = new StringBuilder();
        Row([
            "eval_run_id", "model", "question_id", "chain_id", "step", "repetition", "language", "role", "expected_kind", "expected_tier", "outcome", "error_code", "infra_error",
            "actual_tier", "tier_match", "passed", "failure_reason", "diff_summary", "tokens_in", "tokens_cache_read", "tokens_cache_write", "tokens_out", "cost_usd",
            "first_text_ms", "total_ms", "run_id",
        ]);
        foreach (var (question, answer) in run.Verdicts.SelectMany(verdict => verdict.Answers.Select(answer => (verdict.Question, answer))))
        {
            Row([
                run.EvalRunId, run.Versions.Model, question.Id, question.ChainId, question.Step, answer.Repetition, question.Language, question.Role, question.Expected.Kind,
                question.Expected.Tier, answer.Outcome, answer.ErrorCode, answer.IsInfraError, answer.ActualTier, answer.TierMatch, answer.Passed, answer.FailureReason,
                answer.Difference, answer.TokensIn, answer.TokensCacheRead, answer.TokensCacheWrite, answer.TokensOut, answer.CostUsd, answer.FirstTextMs, answer.TotalMs, answer.RunId,
            ]);
        }

        return text.ToString();

        void Row(object?[] values) => text.AppendJoin(',', values.Select(value =>
        {
            var field = Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
            return field.AsSpan().IndexOfAny(",\"\r\n") >= 0 ? $"\"{field.Replace("\"", "\"\"", StringComparison.Ordinal)}\"" : field;
        })).Append('\n');
    }

    private static void Heading(StringBuilder text, string heading)
    {
        Line(text);
        Line(text, $"## {heading}");
        Line(text);
    }

    private static void Table(StringBuilder text, string[] header, IEnumerable<string[]> rows)
    {
        Row(header);
        Row([.. header.Select(_ => "---")]);
        foreach (var row in rows)
        {
            Row([.. row.Select(cell => cell.Replace("|", "\\|", StringComparison.Ordinal).ReplaceLineEndings(" "))]);
        }

        void Row(string[] cells) => Line(text, $"| {string.Join(" | ", cells)} |");
    }

    private static void Line(StringBuilder text, string line = "") => text.Append(line).Append('\n');

    private static string Text(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);
}
