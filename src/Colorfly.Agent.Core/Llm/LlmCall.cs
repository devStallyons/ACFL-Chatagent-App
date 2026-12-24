using Colorfly.Agent.Core.Runs;
using Microsoft.Extensions.AI;

namespace Colorfly.Agent.Core.Llm;

/// <summary>What a model call is for, as stored in <c>app.llm_call</c>.</summary>
public enum LlmPurpose
{
    Loop,

    /// <summary>The second attempt after a failed number check.</summary>
    Regenerate,

    Summary,
}

/// <summary>
/// What the adapter has to know about a call beside messages and tools. It travels in the
/// <see cref="ChatOptions"/>, and the adapter notes the measurements in it.
/// </summary>
/// <param name="Run">The run the call belongs to.</param>
/// <param name="Purpose">What it is for.</param>
/// <param name="Seq">Number of the call in the run, from 1; 0 for the summary, which is written after the run.</param>
/// <param name="Effort">Value of <c>output_config.effort</c>.</param>
/// <param name="PrefixHash">SHA-256 of the cached prefix, in hex.</param>
public sealed record LlmCall(RunContext Run, LlmPurpose Purpose, int Seq, string Effort, string PrefixHash)
{
    private const string Key = "colorfly.llm_call";
    private const string CacheKey = "colorfly.cache";
    private const string ErrorKey = "colorfly.is_error";

    /// <summary>The model of the run (<see cref="ModelSwitch"/>); null for <see cref="LlmOptions.ModelInUse"/>.</summary>
    public string? Model { get; init; }

    /// <summary>Time from sending the last attempt to its first event.</summary>
    public TimeSpan? FirstEvent { get; set; }

    /// <summary>The tokens reported so far, of all attempts; also set when the call is cancelled or breaks off.</summary>
    public LlmUsage? Usage { get; set; }

    /// <summary>Why the model stopped, as the provider named it. Null while it has not.</summary>
    public string? StopReason { get; set; }

    public void AttachTo(ChatOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        (options.AdditionalProperties ??= [])[Key] = this;
    }

    /// <exception cref="InvalidOperationException">The options have none.</exception>
    public static LlmCall Of(ChatOptions? options) =>
        options?.AdditionalProperties?.TryGetValue(Key, out var value) == true && value is LlmCall call
            ? call
            : throw new InvalidOperationException("The model call has no LlmCall.");

    /// <summary>Asks for a cache breakpoint behind this content.</summary>
    public static void MarkCached(AIContent content)
    {
        ArgumentNullException.ThrowIfNull(content);
        (content.AdditionalProperties ??= [])[CacheKey] = true;
    }

    public static bool IsCached(AIContent content)
    {
        ArgumentNullException.ThrowIfNull(content);
        return content.AdditionalProperties?.ContainsKey(CacheKey) == true;
    }

    /// <summary>The breakpoint behind the last message moves on with every call.</summary>
    public static void UnmarkCached(AIContent content)
    {
        ArgumentNullException.ThrowIfNull(content);
        content.AdditionalProperties?.Remove(CacheKey);
    }

    public static void MarkError(FunctionResultContent content)
    {
        ArgumentNullException.ThrowIfNull(content);
        (content.AdditionalProperties ??= [])[ErrorKey] = true;
    }

    public static bool IsError(FunctionResultContent content)
    {
        ArgumentNullException.ThrowIfNull(content);
        return content.AdditionalProperties?.ContainsKey(ErrorKey) == true;
    }
}

/// <param name="Input">Input tokens that neither came from the cache nor went into it.</param>
/// <param name="CacheRead">Input tokens read from the cache.</param>
/// <param name="CacheWrite">Input tokens written to the cache.</param>
/// <param name="Output">Output tokens, with thinking.</param>
public sealed record LlmUsage(int Input, int CacheRead, int CacheWrite, int Output)
{
    public int TotalInput => Input + CacheRead + CacheWrite;

    public static LlmUsage Add(LlmUsage left, LlmUsage right)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        return new(left.Input + right.Input, left.CacheRead + right.CacheRead, left.CacheWrite + right.CacheWrite, left.Output + right.Output);
    }
}

/// <summary>Why the model stopped, beyond the reasons <see cref="ChatFinishReason"/> has.</summary>
public static class StopReasons
{
    /// <summary>The safety classifiers of the provider declined.</summary>
    public static readonly ChatFinishReason Refusal = new("refusal");
}
