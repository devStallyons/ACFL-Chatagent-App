namespace Colorfly.Agent.Core.Runs.Events;

/// <summary><c>colorfly.clarification</c>: a question back to the user (E03 §5.5.5). Send its text as a message first.</summary>
/// <param name="ClarificationId"><c>cl_</c> and the random part; comes back with the answer.</param>
/// <param name="MessageId">The text message with the question.</param>
/// <param name="Question">At most 300 characters.</param>
/// <param name="Options">At most 4.</param>
/// <param name="AllowFreeText">Whether the user may also type an answer.</param>
public sealed record ClarificationPart(
    string ClarificationId, string MessageId, string Question, IReadOnlyList<ClarificationOption> Options, bool AllowFreeText) : RunPart
{
    public override string EventName => "colorfly.clarification";
}

public sealed record ClarificationOption(string Id, string Label);
