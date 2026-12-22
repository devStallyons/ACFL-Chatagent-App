using System.Text.Json;
using System.Text.Json.Nodes;
using Colorfly.Agent.Core.Answers;
using Colorfly.Agent.Core.Conversations;
using Colorfly.Agent.Core.Exports;
using Colorfly.Agent.Core.Language;
using Colorfly.Agent.Core.Runs;
using Colorfly.Agent.Core.Runs.Events;

namespace Colorfly.Agent.Core.Tools;

/// <summary>
/// Does the work of one tool. Registering an implementation is all it takes: the model is offered exactly the tools of
/// <c>tools/manifest.yaml</c> that have a backend.
/// </summary>
/// <remarks>
/// The tenant and the user come from <see cref="ToolCall.Run"/>, never from the arguments. These exceptions end the run
/// instead of going back to the model: <see cref="RunFailedException"/> (for example <c>QUERY_REJECTED</c> when the Tier 3
/// corrections are used up), <see cref="Tenancy.TenantDbUnavailableException"/> and everything unexpected.
/// <see cref="NotFoundException"/> becomes the tool error <c>NOT_FOUND</c>, and <see cref="TimeRangeException"/>
/// <c>INVALID_TIME_RANGE</c>.
/// </remarks>
public interface IToolBackend
{
    /// <summary>Name of the tool in the manifest.</summary>
    string Name { get; }

    Task<ToolResult> ExecuteAsync(ToolCall toolCall, CancellationToken ct);
}

/// <param name="Run">The run, with the tenant and the user.</param>
/// <param name="Arguments">Already checked against the schema of the tool.</param>
/// <param name="Question">What the user wrote.</param>
/// <param name="Today">Today in India, the same for the whole run.</param>
/// <param name="Language">Language of the answer, for labels.</param>
/// <param name="LastQuery">The last query of the thread, or null.</param>
public sealed record ToolCall(
    RunContext Run, JsonElement Arguments, string Question, DateOnly Today, ReplyLanguage Language, LastQuerySpec? LastQuery);

/// <summary>What a tool gives back: an error for the model, or a body with optional extras for the loop.</summary>
public sealed record ToolResult
{
    private ToolResult()
    {
    }

    public ToolError? Error { get; private init; }

    /// <summary>
    /// Fields the model may trust: ids, definitions and numbers. Text from the tenant database does not belong here but
    /// into <see cref="Untrusted"/>.
    /// </summary>
    public JsonObject Body { get; private init; } = [];

    /// <summary>Text from the tenant database, for example looked-up names. The loop marks it as data (BR-AGT-E05-08).</summary>
    public IReadOnlyList<string> Untrusted { get; init; } = [];

    /// <summary>The answer of a data tool. The loop adds columns, totals and sample rows to the body.</summary>
    public DataAnswer? Data { get; init; }

    /// <summary>The file an output tool has made. The loop sends it behind the answer.</summary>
    public ExportedFile? File { get; init; }

    /// <summary>
    /// A file that a background job makes (E09 UC-EXP-02). Before the run ends the loop waits for it a while, and sends it
    /// like <see cref="File"/> when it is ready in time; otherwise the job puts it into the thread.
    /// </summary>
    public ExportedFile? PendingFile { get; init; }

    /// <summary>A notice the loop sends at once, inside the step of the tool, such as "Preparing a large file".</summary>
    public Runs.Events.NoticePart? Notice { get; init; }

    /// <summary>A card the user must approve; the loop sends it and ends the run with <c>proposed</c> (E10).</summary>
    public ConfirmationPart? Confirmation { get; init; }

    /// <summary>
    /// For <c>explain_last_answer</c>: the loop sends it and ends the run with <c>answered</c> (E08 UC-ANS-04). Also beside
    /// the error <c>NO_PREVIOUS_ANSWER</c>, whose fixed sentence it carries.
    /// </summary>
    public Explanation? Explanation { get; init; }

    /// <summary>For <c>search_catalogue</c>: nothing fits in Tier 1 and 2, and the role may use Tier 3.</summary>
    public bool Tier3Allowed { get; init; }

    /// <summary>
    /// When the result is ambiguous: the choices. If the model does not get any further, the loop asks the user with them
    /// (E05 §3.2, 9a).
    /// </summary>
    public IReadOnlyList<ClarificationChoice> Choices { get; init; } = [];

    /// <summary>What to keep with the message for a year: a JSON object without rows. Null keeps handle and row count.</summary>
    public JsonObject? Summary { get; init; }

    public static ToolResult Success(JsonObject body) => new() { Body = body };

    public static ToolResult Success(DataAnswer data) => new() { Data = data };

    public static ToolResult Failure(ToolError error) => new() { Error = error };
}

/// <param name="Label">Shown to the user, at most 80 characters.</param>
/// <param name="Value">What the choice stands for, at most 200 characters.</param>
public sealed record ClarificationChoice(string Label, string Value);
