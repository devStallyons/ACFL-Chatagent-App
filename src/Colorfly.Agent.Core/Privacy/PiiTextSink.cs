using System.Text;
using Colorfly.Agent.Core.Answers;
using Colorfly.Agent.Core.Runs;
using Colorfly.Agent.Core.Runs.Events;

namespace Colorfly.Agent.Core.Privacy;

/// <summary>
/// Between the agent core and the client: every text of the model is de-tokenised for the user before it is sent (E15
/// UC-SEC-04 step 8), unmasked only for a role that the tenant policy unmasks now. The text with the tokens is kept for
/// the history of the model (<c>llm_text</c>, BR-CONV-E04-18), so no later model call sees a value.
/// </summary>
internal sealed class PiiTextSink(IRunEventSink inner, IPiiTokenizer? tokenizer, RunContext run) : IRunEventSink
{
    public Task StartStepAsync(RunStep runStep, CancellationToken ct) => inner.StartStepAsync(runStep, ct);

    public Task FinishStepAsync(RunStep runStep, CancellationToken ct) => inner.FinishStepAsync(runStep, ct);

    public Task SendAsync(RunPart part, CancellationToken ct) => inner.SendAsync(part, ct);

    public async Task<string> SendTextAsync(IAsyncEnumerable<string> chunks, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(chunks);

        // The texts of the agent core are complete before they are sent; the pieces only make the stream.
        var text = new StringBuilder();
        await foreach (var chunk in chunks.WithCancellation(ct))
        {
            text.Append(chunk);
        }

        var model = text.ToString();
        if (!PiiTokens.HasAny(model))
        {
            return await inner.SendTextAsync(TextChunks.Of(model, ct), ct);
        }

        var display = await DisplayOfAsync(model, ct);
        return await inner.SendTextAsync(TextChunks.Of(display, ct), model, ct);
    }

    /// <summary>A text of the model as the user may see it.</summary>
    public Task<string> DisplayOfAsync(string text, CancellationToken ct) => tokenizer is null
        ? Task.FromResult(PiiTokens.Replace(text, _ => PiiMasker.Masked))
        : tokenizer.DetokeniseAsync(run.Caller, run.ThreadId, text, PiiMasker.SeesPii(run.Caller), ct);
}
