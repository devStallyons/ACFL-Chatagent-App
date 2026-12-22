namespace Colorfly.Agent.Core.Llm;

/// <summary>Keeps one row per model call in <c>app.llm_call</c> (E05 §6).</summary>
public interface ILlmCallStore
{
    /// <exception cref="Runs.RunStoreException">The agent database cannot be used.</exception>
    Task AddAsync(LlmCallRecord record, CancellationToken ct);
}

/// <summary>A finished or failed call. Counts and times only: no text of a question, an answer or a prompt (BR-AGT-E05-18).</summary>
/// <param name="Call">Run, purpose, effort and prefix, and what was measured.</param>
/// <param name="Route">Where it went.</param>
/// <param name="WireModel">Model id as sent.</param>
/// <param name="Attempts">1-3; 0 when nothing was sent.</param>
/// <param name="ErrorType">Null when it succeeded.</param>
/// <param name="StartedAt">Start of the first attempt.</param>
/// <param name="Latency">From then to the end, with the pauses between the attempts.</param>
public sealed record LlmCallRecord(
    LlmCall Call,
    LlmRoute Route,
    string WireModel,
    int Attempts,
    string? ErrorType,
    DateTimeOffset StartedAt,
    TimeSpan Latency);
