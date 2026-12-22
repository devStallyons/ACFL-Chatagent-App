namespace Colorfly.Agent.Core.Llm;

public enum LlmFailure
{
    /// <summary>The model cannot be used now; the run ends with <c>LLM_UNAVAILABLE</c>.</summary>
    Unavailable,

    /// <summary>The request was wrong, which is a fault of the agent; the run ends with <c>INTERNAL</c>.</summary>
    Rejected,
}

/// <summary>
/// A model call failed. Never has an inner exception, and its message only has the type of the error: the text of the
/// provider can quote the request.
/// </summary>
/// <param name="failure">What it means for the run.</param>
/// <param name="errorType">At most 40 characters, for example <c>overloaded_error</c>.</param>
/// <param name="retryable">Whether the same request can succeed a moment later.</param>
public sealed class LlmException(LlmFailure failure, string errorType, bool retryable) : Exception($"The model call failed: {errorType}.")
{
    public const string NoApiKey = "no_api_key";

    public const string BreakerOpen = "breaker_open";

    public LlmFailure Failure { get; } = failure;

    public string ErrorType { get; } = errorType;

    public bool Retryable { get; } = retryable;

    /// <summary>How long the provider asks to wait.</summary>
    public TimeSpan? RetryAfter { get; init; }
}
