using System.Runtime.CompilerServices;
using Colorfly.Agent.Core.Runs;

namespace Colorfly.Agent.Api.Chat;

/// <summary>
/// Stands in for the agent core while no Claude API key is set, in Development only: a valid event sequence that says it is
/// a placeholder. It shows no figures, so that nobody takes one for real, and refuses, as it reads no data.
/// </summary>
/// <param name="time">Clock of the pauses.</param>
/// <param name="pause">Pause before each of its five parts.</param>
internal sealed class PlaceholderAgentRunner(TimeProvider time, TimeSpan pause) : IAgentRunner
{
    /// <summary>Setting for the pause in milliseconds; a long one gives time to try out Stop. Only read in Development.</summary>
    public const string PauseSetting = "Api:PlaceholderPauseMilliseconds";

    private static readonly string[] Text =
    [
        "This is a placeholder answer. ",
        "No Claude API key is set (ANTHROPIC_API_KEY), ",
        "so your question was not processed ",
        "and no data was read.",
    ];

    public async Task<RunOutcome> RunAsync(RunContext run, UserTurn turn, IRunEventSink events, CancellationToken ct)
    {
        await events.StartStepAsync(RunStep.Understanding, ct);
        await Task.Delay(pause, time, ct);
        await events.FinishStepAsync(RunStep.Understanding, ct);
        await events.StartStepAsync(RunStep.Composing, ct);
        await events.SendTextAsync(WriteAsync(ct), ct);
        await events.FinishStepAsync(RunStep.Composing, ct);
        return new(RunOutcomeKind.Refused, Tier: null);
    }

    private async IAsyncEnumerable<string> WriteAsync([EnumeratorCancellation] CancellationToken ct)
    {
        foreach (var piece in Text)
        {
            await Task.Delay(pause, time, ct);
            yield return piece;
        }
    }
}
