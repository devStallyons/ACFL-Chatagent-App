using System.Text.Json.Nodes;
using Colorfly.Agent.Core.Conversations;

namespace Colorfly.Agent.Core.Tools;

/// <summary>An error for the model, never for the user (E05 §5.2).</summary>
/// <param name="Code">One of <see cref="ToolErrorCodes"/> or <see cref="SpecErrorCodes"/>, or a code of E06, E07 or E09.</param>
/// <param name="Message">Plain English. No connection details, and no text from the tenant database.</param>
/// <param name="Path">JSON pointer into the arguments, or null.</param>
/// <param name="ValidOptions">What would have been right. Ids and fixed words only: the model reads them as our text.</param>
/// <param name="Retryable">Whether the model can do better with other arguments.</param>
public sealed record ToolError(string Code, string Message, string? Path, IReadOnlyList<string> ValidOptions, bool Retryable)
{
    public ToolError(string code, string message, bool retryable = true)
        : this(code, message, null, [], retryable)
    {
    }

    /// <summary>More fields for the model beside the others, for example the broken rules of an SQL statement.</summary>
    public JsonObject? Details { get; init; }

    /// <summary>A field of the arguments that the tool does not have. For the audit trail only: the model does not get it back.</summary>
    public string? UnknownField { get; init; }

    public static ToolError From(SpecError error)
    {
        ArgumentNullException.ThrowIfNull(error);
        return new(error.Code, error.Message, error.Path, error.ValidOptions, Retryable: error.Code != SpecErrorCodes.NotForSql);
    }

    public JsonObject ToJson()
    {
        var error = new JsonObject
        {
            ["code"] = Code,
            ["message"] = Message,
            ["path"] = Path,
            ["validOptions"] = new JsonArray([.. ValidOptions.Select(option => (JsonNode)option)]),
            ["retryable"] = Retryable,
        };
        foreach (var (name, value) in Details ?? [])
        {
            error[name] = value?.DeepClone();
        }

        return new() { ["error"] = error };
    }
}

/// <summary>The errors the loop raises itself.</summary>
public static class ToolErrorCodes
{
    /// <summary>The tool does not exist or is not offered in this run.</summary>
    public const string NotAvailable = "TOOL_NOT_AVAILABLE";

    public const string InvalidArguments = "INVALID_ARGUMENTS";

    public const string InvalidTimeRange = "INVALID_TIME_RANGE";

    /// <summary>A second data tool in the same step.</summary>
    public const string OneDataQuery = "ONE_DATA_QUERY_PER_STEP";

    /// <summary>Too many calls in the step or in the run (DR-0162).</summary>
    public const string ToolLimit = "TOOL_LIMIT";

    /// <summary>A question to the user is no longer possible in this run.</summary>
    public const string ClarificationLimit = "CLARIFICATION_LIMIT";

    /// <summary>SQL of the model before the catalogue search has allowed it (BR-AGT-E05-06).</summary>
    public const string TierOrder = "TIER_ORDER";

    /// <summary>The id is unknown, has expired or belongs to somebody else.</summary>
    public const string NotFound = "NOT_FOUND";

    /// <summary>A report or metric took too long after the run had read data already: the model answers with that data.</summary>
    public const string QueryTimeout = "QUERY_TIMEOUT";

    /// <summary><c>explain_last_answer</c> in a thread without a data answer (E08 §5.1).</summary>
    public const string NoPreviousAnswer = "NO_PREVIOUS_ANSWER";
}
