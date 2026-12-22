using System.Text.Json;
using Microsoft.Extensions.AI;

namespace Colorfly.Agent.Core.Tools;

/// <summary>What a tool does, which decides the limits it has (BR-AGT-E05-04).</summary>
public enum ToolKind
{
    /// <summary>Reads names and definitions. Several may run in one step.</summary>
    Metadata,

    /// <summary>Queries the data of the tenant. One per step.</summary>
    Data,

    /// <summary>Makes something from a stored result.</summary>
    Output,

    /// <summary>Handled by the loop itself; ends the run.</summary>
    Control,
}

/// <summary>A tool as described by the data files in <c>tools/</c> (E05 §5.1).</summary>
/// <param name="Name">Name the model calls it by.</param>
/// <param name="Kind">What it does.</param>
/// <param name="Tier3Only">Only offered to roles that may use Tier 3.</param>
/// <param name="Strict">Whether the API enforces the schema. The arguments are checked again either way.</param>
/// <param name="Description">Text for the model.</param>
/// <param name="Schema">The whole input schema, with every limit. Checks the arguments.</param>
/// <param name="WireSchema">The same schema in the subset the API accepts; the other limits are in the descriptions.</param>
public sealed record ToolDefinition(
    string Name, ToolKind Kind, bool Tier3Only, bool Strict, string Description, JsonElement Schema, JsonElement WireSchema);

/// <summary>Names the loop knows.</summary>
public static class ToolNames
{
    public const string SearchCatalogue = "search_catalogue";

    public const string RunGuardedSql = "run_guarded_sql";

    public const string CreateExport = "create_export";

    public const string AskClarification = "ask_clarification";

    /// <summary>"How was this calculated?" (E08 UC-ANS-04, DR-0121): no query, and the run ends with the explanation.</summary>
    public const string ExplainLastAnswer = "explain_last_answer";

    public const string LookupValues = "lookup_values";
}

/// <summary>A tool as <see cref="IChatClient"/> takes it. It cannot be called through it.</summary>
public sealed class ToolDeclaration(ToolDefinition definition) : AIFunctionDeclaration
{
    public ToolDefinition Definition { get; } = definition;

    public override string Name => Definition.Name;

    public override string Description => Definition.Description;

    public override JsonElement JsonSchema => Definition.WireSchema;
}
