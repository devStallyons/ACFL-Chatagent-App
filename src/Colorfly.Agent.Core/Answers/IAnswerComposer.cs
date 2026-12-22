using Colorfly.Agent.Core.Language;
using Colorfly.Agent.Core.Runs;
using Colorfly.Agent.Core.Runs.Events;

namespace Colorfly.Agent.Core.Answers;

/// <summary>Sends a data answer to the user (E08): interpretation line, table, chart and text in their order.</summary>
public interface IAnswerComposer
{
    /// <summary>The loop has opened the step <see cref="RunStep.Composing"/> and closes it.</summary>
    Task ComposeAsync(ComposeRequest request, IRunEventSink events, CancellationToken ct);
}

/// <param name="Run">The run.</param>
/// <param name="Answer">The query and its stored result.</param>
/// <param name="Interpretation">The line to send.</param>
/// <param name="Narrative">Checked text; null when its numbers could not be verified or there are no figures to write about.</param>
/// <param name="Notice">Why there is no text; null when there is one.</param>
/// <param name="Display">The chart the model suggests, or null. Its fields are not checked against the result.</param>
/// <param name="Language">Language of the answer.</param>
public sealed record ComposeRequest(
    RunContext Run,
    DataAnswer Answer,
    InterpretationPart Interpretation,
    string? Narrative,
    NoticePart? Notice,
    DisplayWish? Display,
    ReplyLanguage Language);

/// <summary>The <c>display</c> of E05 §5.1.</summary>
/// <param name="Chart"><c>bar</c>, <c>line</c>, <c>pie</c>, <c>stackedBar</c> or <c>none</c>.</param>
/// <param name="X">Column for the axis.</param>
/// <param name="Y">1-3 measures.</param>
/// <param name="Series">Column that splits the data, or null.</param>
public sealed record DisplayWish(string Chart, string? X, IReadOnlyList<string>? Y, string? Series);
