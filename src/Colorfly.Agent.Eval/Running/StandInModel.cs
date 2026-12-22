using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Colorfly.Agent.Core.Llm;
using Colorfly.Agent.Core.Runs;
using Colorfly.Agent.Core.Tools;
using Colorfly.Agent.Eval.Golden;
using Microsoft.Extensions.AI;

namespace Colorfly.Agent.Eval.Running;

/// <summary>
/// Plays the model, to try out the evaluation itself in Development. It answers every question with its own reference, so
/// everything is right, except where the script says what it does instead. It makes no call, writes no
/// <c>app.llm_call</c> and its cost is made up.
/// </summary>
internal sealed class StandInModel(StandInScript script, SpendMeter meter) : IChatClient
{
    private const string Intro = "[stand-in] ";

    private readonly ConcurrentDictionary<RunId, (GoldenQuestion Question, int Repetition)> questions = new();

    /// <summary>Tells what the run is about.</summary>
    public void Expect(RunId run, GoldenQuestion question, int repetition) => questions[run] = (question, repetition);

    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var call = LlmCall.Of(options);
        var (question, repetition) = questions[call.Run.RunId];
        var act = script.Answers.GetValueOrDefault(question.Id) is { } scripted && (scripted.Repetitions is not { } only || only.Contains(repetition))
            ? scripted
            : DefaultOf(question.Expected);
        if (act.Unavailable)
        {
            throw new RunFailedException(RunErrorCode.LlmUnavailable, "the stand-in plays an outage");
        }

        meter.Add(call.Run.RunId, script.Usage);
        var steps = StepsOf(act);
        return Task.FromResult(call.Seq <= steps.Count
            ? new ChatResponse(new ChatMessage(ChatRole.Assistant, [steps[call.Seq - 1]])) { FinishReason = ChatFinishReason.ToolCalls }
            : new ChatResponse(new ChatMessage(ChatRole.Assistant, FinalOf(act).ToJsonString())) { FinishReason = ChatFinishReason.Stop });
    }

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    public void Dispose()
    {
    }

    private static StandInAnswer DefaultOf(Expectation expected) => expected.Kind switch
    {
        ExpectedKind.Clarification => new() { Clarify = true },
        ExpectedKind.ResultSet => expected.Reference switch
        {
            { Sql: { } sql } => new() { Sql = sql },
            { Kind: ReferenceKind.Report, Arguments: { } arguments } => new() { Tool = ReferenceRunner.ReportTool, Arguments = arguments },
            { Arguments: { } arguments } => new() { Tool = ReferenceRunner.MetricTool, Arguments = arguments },
            _ => new() { Refuse = true },
        },
        _ => new() { Refuse = true },
    };

    private static List<FunctionCallContent> StepsOf(StandInAnswer act) =>
        act.Clarify ? [CallOf(ToolNames.AskClarification, new JsonObject
        {
            ["question"] = Intro + "What do you mean?",
            ["options"] = new JsonArray(),
            ["allowFreeText"] = true,
        })]
        : act.Sql is { } sql ?
        [
            // SQL is only allowed after a search that has found nothing.
            CallOf(ToolNames.SearchCatalogue, new() { ["query"] = "zzqx", ["kind"] = "any" }),
            CallOf(ToolNames.RunGuardedSql, new() { ["sql"] = sql, ["purpose"] = "Stand-in query" }),
        ]
        : act is { Tool: { } tool, Arguments: { } arguments } ? [CallOf(tool, JsonObject.Create(arguments)!)]
        : [];

    private static FunctionCallContent CallOf(string tool, JsonObject arguments) =>
        new($"call_{Guid.NewGuid():N}", tool, arguments.ToDictionary(argument => argument.Key, argument => (object?)argument.Value));

    private static JsonObject FinalOf(StandInAnswer act) => act.Refuse
        ? new() { ["type"] = "refusal", ["text"] = Intro + "I cannot help with that.", ["refusalCategory"] = "unsupported" }
        : new() { ["type"] = "answer", ["text"] = Intro + (act.Text ?? "Here is the result.") };
}

/// <summary>What the stand-in does (<c>eval run --stand-in file.json</c>).</summary>
internal sealed record StandInScript
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow,
    };

    /// <summary>By question id; the others get the right answer.</summary>
    public IReadOnlyDictionary<string, StandInAnswer> Answers { get; init; } = new Dictionary<string, StandInAnswer>();

    /// <summary>Tokens of every call, made up.</summary>
    public LlmUsage Usage { get; init; } = new(1_500, 20_000, 0, 300);

    /// <exception cref="FormatException">The file is not a script.</exception>
    public static StandInScript Read(string file)
    {
        try
        {
            return JsonSerializer.Deserialize<StandInScript>(File.ReadAllText(file), Json) ?? throw new FormatException("is empty");
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            throw new FormatException(ex is JsonException ? "is not a script of the stand-in" : "cannot be read", ex);
        }
    }
}

/// <summary>One answer: a tool with its arguments, SQL, a question back, a refusal, an outage, or only a text.</summary>
internal sealed record StandInAnswer
{
    public string? Tool { get; init; }

    public JsonElement? Arguments { get; init; }

    public string? Sql { get; init; }

    public bool Clarify { get; init; }

    public bool Refuse { get; init; }

    public bool Unavailable { get; init; }

    public string? Text { get; init; }

    /// <summary>Only in these repetitions; null for all.</summary>
    public IReadOnlyList<int>? Repetitions { get; init; }
}
