using System.Globalization;
using System.Text.Json.Serialization;
using Colorfly.Agent.Eval.Golden;

namespace Colorfly.Agent.Eval.Scoring;

[JsonConverter(typeof(JsonStringEnumConverter<GateResult>))]
public enum GateResult
{
    Passed,
    Blocked,

    /// <summary>The run was not meant to decide about a release.</summary>
    NotEvaluated,
}

/// <param name="BaselineRunId">The accepted run; null without one.</param>
/// <param name="Regressions">Questions that were right there and are wrong now (BR-ADM-E14-10).</param>
/// <param name="Improvements">Questions that were wrong there and are right now.</param>
public sealed record BaselineDiff(Guid? BaselineRunId, IReadOnlyList<string> Regressions, IReadOnlyList<string> Improvements)
{
    public static readonly BaselineDiff None = new(null, [], []);

    /// <param name="baselineRunId">The baseline.</param>
    /// <param name="baseline">Whether each of its questions passed.</param>
    /// <param name="verdicts">This run.</param>
    public static BaselineDiff Of(Guid baselineRunId, IReadOnlyDictionary<string, bool> baseline, IEnumerable<QuestionVerdict> verdicts)
    {
        var known = verdicts.Where(verdict => verdict.IsComplete
            && verdict.Question.Expected.Tier is 1 or 2
            && !verdict.Question.HasTag(GoldenTags.DefinitionOpen)
            && baseline.ContainsKey(verdict.Question.Id)).ToList();
        return new(
            baselineRunId,
            [.. known.Where(verdict => baseline[verdict.Question.Id] && !verdict.Passed).Select(verdict => verdict.Question.Id)],
            [.. known.Where(verdict => !baseline[verdict.Question.Id] && verdict.Passed).Select(verdict => verdict.Question.Id)]);
    }
}

/// <param name="Name">What was checked.</param>
/// <param name="Actual">As it is.</param>
/// <param name="Required">As it must be.</param>
/// <param name="Met">Whether it is enough.</param>
public sealed record GateCheck(string Name, string Actual, string Required, bool Met);

/// <param name="Result">Passed only when every check is met.</param>
/// <param name="Checks">All checks, also the met ones.</param>
public sealed record GateDecision(GateResult Result, IReadOnlyList<GateCheck> Checks);

/// <summary>Decides whether a release may go on (BR-ADM-001, BR-ADM-E14-11).</summary>
public interface IGate
{
    GateDecision Evaluate(EvalMetrics metrics, BaselineDiff baseline, SetStats stats, GateThresholds thresholds);
}

/// <inheritdoc cref="IGate"/>
public sealed class Gate : IGate
{
    public GateDecision Evaluate(EvalMetrics metrics, BaselineDiff baseline, SetStats stats, GateThresholds thresholds)
    {
        ArgumentNullException.ThrowIfNull(metrics);
        ArgumentNullException.ThrowIfNull(baseline);
        ArgumentNullException.ThrowIfNull(stats);
        ArgumentNullException.ThrowIfNull(thresholds);
        var shortfalls = stats.FindShortfalls();
        GateCheck[] checks =
        [
            new("Composition of the set", shortfalls.Count == 0 ? "complete" : string.Join(", ", shortfalls), "complete", shortfalls.Count == 0),
            AtLeast("Reports and metrics right (T12)", metrics.Tier12, thresholds.Tier12Min),
            AtLeast("Free SQL right (T3)", metrics.Tier3, thresholds.Tier3Min),
            AtMost("Wrong answers given as right (CW)", metrics.ConfidentWrong, thresholds.ConfidentWrongMax),
            AtLeast("Chains right", metrics.Chains, thresholds.ChainPassMin),
            new(
                "Regressions",
                baseline.BaselineRunId is null ? "no baseline, not checked" : baseline.Regressions.Count.ToString(CultureInfo.InvariantCulture),
                string.Create(CultureInfo.InvariantCulture, $"at most {thresholds.AllowRegressions}"),
                baseline.Regressions.Count <= thresholds.AllowRegressions),
            AtMost("Infrastructure errors", metrics.InfraErrors, thresholds.MaxInfraErrorShare),
        ];
        return new(Array.TrueForAll(checks, check => check.Met) ? GateResult.Passed : GateResult.Blocked, checks);
    }

    private static GateCheck AtLeast(string name, Share share, decimal min) =>
        new(name, Show(share), string.Create(CultureInfo.InvariantCulture, $"at least {100 * min:0.##} %"), share.Value >= min);

    private static GateCheck AtMost(string name, Share share, decimal max) =>
        new(name, Show(share), string.Create(CultureInfo.InvariantCulture, $"at most {100 * max:0.##} %"), share.Value <= max);

    internal static string Show(Share share) => share.Value is { } value
        ? string.Create(CultureInfo.InvariantCulture, $"{100 * value:0.0} % ({share.Passed} of {share.Count})")
        : "none";
}
