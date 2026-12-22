using System.Text.Json;
using Colorfly.Agent.Core.Conversations;

namespace Colorfly.Agent.Core.Runs;

/// <summary>
/// What the agent core did in one run beside what the user has seen: its tool calls and the tokens it used. It is stored
/// with the assistant message when the run ends, however it ends (E04 §3.1). Safe to use from several threads.
/// </summary>
public sealed class RunJournal
{
    private const int MaxNameLength = 64;

    private readonly Lock gate = new();
    private readonly List<MessagePart> parts = [];
    private int? inputTokens;
    private int? outputTokens;

    /// <summary>What the answer was calculated from, for the audit record; null without a data answer.</summary>
    public QuerySpec? AnsweredSpec { get; set; }

    /// <summary>Why the question was refused, for the audit record.</summary>
    public string? RefusalCategory { get; set; }

    /// <param name="name">Tool name as the model wrote it; cut after 64 characters.</param>
    /// <param name="arguments">A JSON object.</param>
    public void AddToolCall(string name, JsonElement arguments) => Add(MessagePartType.ToolCall, name, arguments);

    /// <param name="name">Tool name; cut after 64 characters.</param>
    /// <param name="summary">
    /// A JSON object without rows: handle, columns, row count or error code. Messages are kept for a year, results for a
    /// week (DR-0105).
    /// </param>
    public void AddToolResult(string name, JsonElement summary) => Add(MessagePartType.ToolResult, name, summary);

    /// <summary>Adds the tokens of one model call; the input includes what came from the cache or went into it.</summary>
    public void AddTokens(int input, int output)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(input);
        ArgumentOutOfRangeException.ThrowIfNegative(output);
        lock (gate)
        {
            inputTokens = (inputTokens ?? 0) + input;
            outputTokens = (outputTokens ?? 0) + output;
        }
    }

    /// <summary>What has been noted so far, in order.</summary>
    public (IReadOnlyList<MessagePart> Parts, int? InputTokens, int? OutputTokens) Read()
    {
        lock (gate)
        {
            return ([.. parts], inputTokens, outputTokens);
        }
    }

    private void Add(MessagePartType type, string name, JsonElement value)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        if (value.ValueKind != JsonValueKind.Object)
        {
            throw new ArgumentException("Must be a JSON object.", nameof(value));
        }

        var part = new MessagePart(Text: null, name[..Math.Min(name.Length, MaxNameLength)], value.GetRawText()) { Type = type };
        lock (gate)
        {
            parts.Add(part);
        }
    }
}
