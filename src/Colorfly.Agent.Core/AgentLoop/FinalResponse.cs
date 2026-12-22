using System.Text.Json;
using Colorfly.Agent.Core.Answers;
using Colorfly.Agent.Core.Tools;

namespace Colorfly.Agent.Core.AgentLoop;

/// <summary>The structured answer the model ends a run with (E05 §5.1.13).</summary>
internal sealed record FinalResponse(string Type, string Text, string? RefusalCategory, string? ResultHandle, DisplayWish? Display)
{
    public const string Answer = "answer";
    public const string Refusal = "refusal";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>Null when the text is not what the schema asks for.</summary>
    /// <param name="text">The text of the model.</param>
    /// <param name="schema">The schema of the final response.</param>
    /// <param name="problem">
    /// Why it is null: the path and the rule that failed, without the text itself. The constrained output of the API does
    /// not hold lengths, so an empty text can come through it.
    /// </param>
    public static FinalResponse? Parse(string text, JsonElement schema, out string problem)
    {
        try
        {
            using var document = JsonDocument.Parse(text);
            var (value, error) = SchemaValidator.Check(schema, document.RootElement);
            problem = error is null ? "" : $"{(string.IsNullOrEmpty(error.Path) ? "/" : error.Path)}: {error.Message}";
            return error is null ? value.Deserialize<FinalResponse>(Json) : null;
        }
        catch (JsonException)
        {
            problem = "/: not a JSON object";
            return null;
        }
    }

    /// <summary>The <c>display</c> of a tool call whose arguments have passed their schema; null without one.</summary>
    public static DisplayWish? DisplayOf(JsonElement arguments) =>
        arguments.ValueKind == JsonValueKind.Object && arguments.TryGetProperty("display", out var display) ? display.Deserialize<DisplayWish>(Json) : null;
}
