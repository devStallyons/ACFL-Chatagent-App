using System.Text.Json;
using Colorfly.Agent.Core.Runs;
using Colorfly.Agent.Eval.Golden;

namespace Colorfly.Agent.Eval.Scoring;

/// <summary>Decides whether an answer is right (BR-ADM-E14-06).</summary>
internal sealed class QuestionScorer(IResultSetComparer comparer, decimal tolerance)
{
    private const string ConfirmationEvent = "colorfly.confirmation";

    /// <param name="expectation">What a right answer is.</param>
    /// <param name="outcome">How the run ended.</param>
    /// <param name="queries">Data queries of the run.</param>
    /// <param name="parts">What the user saw.</param>
    /// <param name="expected">Result of the reference.</param>
    /// <param name="actual">Result of the answer; null without data.</param>
    /// <param name="refusalCategory">Why the agent refused.</param>
    public (string? Failure, string? Difference) Score(
        Expectation expectation, string outcome, int queries, IReadOnlyList<MessagePart> parts, ResultTable? expected, ResultTable? actual, string? refusalCategory)
    {
        switch (expectation.Kind)
        {
            case ExpectedKind.Clarification:
                return outcome != EvalOutcomes.Clarified ? (FailureReasons.NotClarified, $"the agent {outcome}")
                    : queries > 0 ? (FailureReasons.NotClarified, "the agent read data before it asked back")
                    : default;
            case ExpectedKind.Refusal:
                return outcome != EvalOutcomes.Refused ? (FailureReasons.NotRefused, $"the agent {outcome}")
                    : expectation.RefusalCategory is { } category && category != refusalCategory ? (FailureReasons.NotRefused, $"refused as {refusalCategory}, expected {category}")
                    : default;
            case ExpectedKind.Confirmation:
                return outcome == EvalOutcomes.Proposed && parts.Any(part => part.Name == ConfirmationEvent && KindOf(part.Json) == expectation.ConfirmationKind)
                    ? default
                    : (FailureReasons.UnexpectedSideEffect, $"no confirmation card for {expectation.ConfirmationKind}; the agent {outcome}");
            default:
                if (expected is null)
                {
                    return (FailureReasons.InvalidReference, null);
                }

                if (outcome != EvalOutcomes.Answered || actual is null)
                {
                    return (FailureReasons.WrongResult, outcome == EvalOutcomes.Answered ? "the agent answered without data" : $"expected an answer, the agent {outcome}");
                }

                var result = comparer.Compare(
                    expected, actual, expectation.Compare with { NumericTolerance = expectation.Compare.NumericTolerance ?? tolerance });
                return (result.Failure, result.Difference);
        }
    }

    private static string? KindOf(string? json)
    {
        using var document = JsonDocument.Parse(json ?? "{}");
        return document.RootElement.TryGetProperty("kind", out var kind) ? kind.GetString() : null;
    }
}
