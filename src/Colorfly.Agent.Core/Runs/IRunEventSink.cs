using Colorfly.Agent.Core.Runs.Events;

namespace Colorfly.Agent.Core.Runs;

/// <summary>Progress steps a client can show (E03 §5.3).</summary>
public enum RunStep
{
    Understanding,
    Querying,
    Composing,
    Exporting,
}

/// <summary>
/// Sends the answer of one run to the client, each part at once. What was sent is also stored with the thread. Steps and
/// texts do not overlap; a call out of order is a bug of the agent core and throws <see cref="InvalidOperationException"/>.
/// After the run was cancelled every call throws <see cref="OperationCanceledException"/>.
/// </summary>
public interface IRunEventSink
{
    Task StartStepAsync(RunStep runStep, CancellationToken ct);

    Task FinishStepAsync(RunStep runStep, CancellationToken ct);

    /// <summary>
    /// Sends one text message. The text must already be checked and safe to show: it cannot be taken back.
    /// </summary>
    /// <param name="chunks">The text in pieces, sent as they come; empty pieces are skipped.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The id of the message, which a clarification refers to.</returns>
    Task<string> SendTextAsync(IAsyncEnumerable<string> chunks, CancellationToken ct);

    /// <summary>
    /// Sends one text message whose form for the model differs from the one the user sees: the model wrote PII tokens,
    /// the user gets values or masks (BR-CONV-E04-18). The history of the thread keeps <paramref name="modelText"/>.
    /// </summary>
    /// <param name="chunks">The text for the user.</param>
    /// <param name="modelText">The text as the model wrote it, with its tokens.</param>
    /// <param name="ct">Cancels the call.</param>
    Task<string> SendTextAsync(IAsyncEnumerable<string> chunks, string modelText, CancellationToken ct) => SendTextAsync(chunks, ct);

    /// <summary>Sends a table, a file or another product part as a <c>colorfly.*</c> event.</summary>
    Task SendAsync(RunPart part, CancellationToken ct);
}
