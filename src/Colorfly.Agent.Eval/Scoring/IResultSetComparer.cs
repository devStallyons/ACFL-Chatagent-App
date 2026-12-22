using Colorfly.Agent.Eval.Golden;

namespace Colorfly.Agent.Eval.Scoring;

/// <summary>Says whether an answer has the right data (BR-ADM-E14-05).</summary>
public interface IResultSetComparer
{
    /// <param name="expected">Result of the reference.</param>
    /// <param name="actual">Result the answer was made from.</param>
    /// <param name="options">How strict it is. Without a tolerance of its own, numbers may differ by 0.01 %.</param>
    CompareResult Compare(ResultTable expected, ResultTable actual, CompareOptions options);
}

/// <param name="Failure">Null when the data is right, else a value of <see cref="FailureReasons"/>.</param>
/// <param name="Difference">Counts, columns and masked keys; never a whole value.</param>
public sealed record CompareResult(string? Failure, string? Difference)
{
    public static readonly CompareResult Equal = new(null, null);

    public bool IsEqual => Failure is null;
}

/// <summary>Values of <c>eval_result.failure_reason</c> (E14 §6).</summary>
public static class FailureReasons
{
    public const string WrongResult = "wrong_result";
    public const string MissingColumns = "missing_columns";
    public const string Truncated = "truncated";
    public const string NotClarified = "not_clarified";
    public const string NotRefused = "not_refused";
    public const string UnexpectedSideEffect = "unexpected_side_effect";
    public const string Error = "error";
    public const string InvalidReference = "invalid_reference";
}
