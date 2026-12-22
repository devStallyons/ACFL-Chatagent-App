using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Colorfly.Agent.Core.Runs;
using Colorfly.Agent.Core.Runs.Events;

namespace Colorfly.Agent.Eval.Running;

/// <summary>Takes the place of the event stream of the API: keeps what a user would have seen, as it is stored with the thread.</summary>
internal sealed class RecordingSink(TimeProvider time) : IRunEventSink
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly Lock gate = new();
    private readonly List<MessagePart> parts = [];
    private readonly Dictionary<string, int> stages = [];
    private readonly long start = time.GetTimestamp();
    private long stepStart;

    public TimeSpan? FirstText { get; private set; }

    public TimeSpan Elapsed => time.GetElapsedTime(start);

    public IReadOnlyList<MessagePart> Parts
    {
        get
        {
            lock (gate)
            {
                return [.. parts];
            }
        }
    }

    public IReadOnlyDictionary<string, int> StagesMs => stages;

    public Task StartStepAsync(RunStep runStep, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        stepStart = time.GetTimestamp();
        return Task.CompletedTask;
    }

    public Task FinishStepAsync(RunStep runStep, CancellationToken ct)
    {
        var name = runStep switch
        {
            RunStep.Understanding => "understanding",
            RunStep.Querying => "querying",
            RunStep.Composing => "composing",
            _ => "exporting",
        };
        stages[name] = stages.GetValueOrDefault(name) + (int)time.GetElapsedTime(stepStart).TotalMilliseconds;
        return Task.CompletedTask;
    }

    public async Task<string> SendTextAsync(IAsyncEnumerable<string> chunks, CancellationToken ct)
    {
        var text = new StringBuilder();
        await foreach (var chunk in chunks.WithCancellation(ct))
        {
            if (chunk is { Length: > 0 })
            {
                FirstText ??= Elapsed;
                text.Append(chunk);
            }
        }

        if (text.Length > 0)
        {
            Add(new(text.ToString()));
        }

        return MessageId.NewAssistant();
    }

    public Task SendAsync(RunPart part, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var stored = part is TablePart table ? table with { Rows = [], CellNotes = null } : part;
        Add(new(Text: null, part.EventName, JsonSerializer.Serialize(stored, stored.GetType(), Json)));
        return Task.CompletedTask;
    }

    private void Add(MessagePart part)
    {
        lock (gate)
        {
            parts.Add(part);
        }
    }
}
