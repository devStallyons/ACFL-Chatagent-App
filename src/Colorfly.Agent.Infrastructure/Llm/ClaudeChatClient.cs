using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Anthropic;
using Anthropic.Core;
using Anthropic.Helpers;
using Anthropic.Models.Messages;
using Colorfly.Agent.Core.Llm;
using Colorfly.Agent.Core.Tools;
using Microsoft.Extensions.AI;

namespace Colorfly.Agent.Infrastructure.Llm;

/// <summary>
/// Calls the Messages API of Anthropic, one attempt per call (E05 §4.1). The answer is streamed, so that a dead
/// connection shows early, and handed over whole, because no text may be used before the output guard has seen it.
/// Sends no beta features and no other model: there is no fallback (DR-0065).
/// </summary>
internal sealed class ClaudeChatClient : IChatClient
{
    private const string Endpoint = "https://api.anthropic.com";

    private readonly LlmOptions settings;
    private readonly TimeProvider time;
    private readonly RetryAfterHandler retryAfter;
    private readonly AnthropicClient client;

    /// <param name="apiKey">Secret. Only the client of the SDK keeps it, and only sends it to <c>api.anthropic.com</c>.</param>
    /// <param name="settings">Model, limits and timeouts.</param>
    /// <param name="time">Clock of the timeouts.</param>
    /// <param name="transport">Replaces the network connection.</param>
    public ClaudeChatClient(string apiKey, LlmOptions settings, TimeProvider time, HttpMessageHandler? transport = null)
    {
        this.settings = settings;
        this.time = time;
        retryAfter = new(time);
        client = new(new ClientOptions
        {
            ApiKey = apiKey,
            BaseUrl = Endpoint, // not from the environment: the key and the questions must not go anywhere else
            HttpClient = new(transport ?? new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                ConnectTimeout = TimeSpan.FromSeconds(10),
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            })
            {
                Timeout = Timeout.InfiniteTimeSpan,
            },
            Handlers = [retryAfter],
            MaxRetries = 0, // ResilientChatClient knows the limits of a run
            Timeout = TimeSpan.FromSeconds(settings.Timeouts.CallSeconds),
            StreamIdleTimeout = TimeSpan.FromSeconds(settings.Timeouts.CallSeconds),
            OpenTelemetry = false, // its spans could contain the conversation
        });
    }

    /// <exception cref="LlmException">The call failed.</exception>
    public async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var call = LlmCall.Of(options);
        var request = CreateRequest(messages, options!, call);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(settings.Timeouts.FirstEventSeconds), time);
        using var both = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        var wait = retryAfter.Listen();
        try
        {
            return await ReadAsync(request, call, timeout, both.Token);
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }
        catch (Exception ex) when (ClaudeErrors.IsFailure(ex))
        {
            throw ClaudeErrors.Translate(ex, wait.Value); // without the original one: its message can quote the request
        }
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        foreach (var update in (await GetResponseAsync(messages, options, cancellationToken)).ToChatResponseUpdates())
        {
            yield return update;
        }
    }

    public object? GetService(System.Type serviceType, object? serviceKey = null)
    {
        ArgumentNullException.ThrowIfNull(serviceType);
        return serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;
    }

    public void Dispose()
    {
        client.Dispose();
        retryAfter.Dispose();
    }

    // ---- Request ----

    private MessageCreateParams CreateRequest(IEnumerable<ChatMessage> messages, ChatOptions chat, LlmCall call)
    {
        var all = messages.ToList();
        var system = all.Where(message => message.Role == ChatRole.System)
            .SelectMany(message => message.Contents.OfType<TextContent>())
            .Select(TextBlockOf)
            .ToList();
        var output = new OutputConfig { Effort = call.Effort };
        if (chat.ResponseFormat is ChatResponseFormatJson { Schema: { } schema })
        {
            output = output with
            {
                Format = new JsonOutputFormat { Schema = schema.EnumerateObject().ToDictionary(property => property.Name, property => property.Value) },
            };
        }

        var request = new MessageCreateParams
        {
            Model = call.Model ?? settings.ModelInUse,
            MaxTokens = Math.Min(chat.MaxOutputTokens ?? settings.MaxTokens, settings.MaxTokens),
            System = new MessageCreateParamsSystem(system),
            Messages = [.. all.Where(message => message.Role != ChatRole.System).Select(MessageOf)],
            Thinking = new ThinkingConfigAdaptive(),
            OutputConfig = output,
        };
        var tools = chat.Tools?.Cast<ToolDeclaration>().Select(tool => tool.Definition).ToList() ?? [];
        if (tools.Count == 0)
        {
            return request;
        }

        request = request with { Tools = [.. tools.Select((tool, index) => ToolOf(tool, index == tools.Count - 1))] };

        // The tools stay named, so that the cached tools and system prompt hold; "none" only forbids calling them. The API
        // does not reuse the cached messages for such a call, which is rare: only the last call of a run (RunLoop).
        return chat.ToolMode is NoneChatToolMode ? request with { ToolChoice = new ToolChoiceNone() } : request;
    }

    /// <summary>One breakpoint stands behind the last tool, so a new system prompt does not cost the tools again.</summary>
    private ToolUnion ToolOf(ToolDefinition tool, bool isLast)
    {
        var json = new JsonObject
        {
            ["name"] = tool.Name,
            ["description"] = tool.Description,
            ["input_schema"] = JsonNode.Parse(tool.WireSchema.GetRawText()),
        };
        if (tool.Strict)
        {
            json["strict"] = true;
        }

        if (isLast)
        {
            json["cache_control"] = new JsonObject { ["type"] = "ephemeral", ["ttl"] = settings.CacheTtl };
        }

        return new(JsonSerializer.SerializeToElement(json));
    }

    private MessageParam MessageOf(ChatMessage message)
    {
        var blocks = message.Contents.Select(BlockOf).ToList();
        return message.Role == ChatRole.Assistant
            ? new AssistantMessageParam { Content = blocks }
            : new UserMessageParam { Content = blocks };
    }

    private ContentBlockParam BlockOf(AIContent content) => content switch
    {
        // Blocks of the model go back as they came, or its thinking is refused.
        { RawRepresentation: JsonElement json } => new(json),
        TextContent text => TextBlockOf(text),
        FunctionResultContent result => ToolResultOf(result),
        _ => throw new InvalidOperationException($"{content.GetType().Name} cannot be sent to the model."),
    };

    private TextBlockParam TextBlockOf(TextContent content) => LlmCall.IsCached(content)
        ? new() { Text = content.Text, CacheControl = Breakpoint }
        : new() { Text = content.Text };

    private ToolResultBlockParam ToolResultOf(FunctionResultContent content)
    {
        var block = new ToolResultBlockParam { ToolUseID = content.CallId, Content = (string)content.Result! };
        if (LlmCall.IsError(content))
        {
            block = block with { IsError = true };
        }

        return LlmCall.IsCached(content) ? block with { CacheControl = Breakpoint } : block;
    }

    private CacheControlEphemeral Breakpoint => new() { Ttl = settings.CacheTtl };

    // ---- Response ----

    private async Task<ChatResponse> ReadAsync(MessageCreateParams request, LlmCall call, CancellationTokenSource timeout, CancellationToken ct)
    {
        var start = time.GetTimestamp();
        var before = call.Usage;
        LlmUsage? now = null;
        var inputs = new Dictionary<long, (string Id, StringBuilder Json)>();
        var aggregator = new MessageContentAggregator();
        (call.FirstEvent, call.StopReason) = (null, null);

        await foreach (var message in aggregator.CollectAsync(client.Messages.CreateStreaming(request, ct)))
        {
            if (call.FirstEvent is null)
            {
                call.FirstEvent = time.GetElapsedTime(start);
                var left = TimeSpan.FromSeconds(settings.Timeouts.CallSeconds) - call.FirstEvent.Value;
                timeout.CancelAfter(left > TimeSpan.Zero ? left : TimeSpan.Zero);
            }

            if (message.TryPickStart(out var started))
            {
                var usage = started.Message.Usage;
                now = new((int)usage.InputTokens, (int)(usage.CacheReadInputTokens ?? 0), (int)(usage.CacheCreationInputTokens ?? 0), (int)usage.OutputTokens);
            }
            else if (message.TryPickDelta(out var delta) && now is not null)
            {
                // These are totals, not additions.
                now = new(
                    (int)(delta.Usage.InputTokens ?? now.Input),
                    (int)(delta.Usage.CacheReadInputTokens ?? now.CacheRead),
                    (int)(delta.Usage.CacheCreationInputTokens ?? now.CacheWrite),
                    (int)delta.Usage.OutputTokens);
            }
            else if (message.TryPickContentBlockStart(out var block) && block.ContentBlock.Value is ToolUseBlock tool)
            {
                inputs[block.Index] = (tool.ID, new());
            }
            else if (message.TryPickContentBlockDelta(out var part) && part.Delta.Value is InputJsonDelta json
                && inputs.TryGetValue(part.Index, out var input))
            {
                input.Json.Append(json.PartialJson);
            }

            call.Usage = before is null || now is null ? now ?? before : LlmUsage.Add(before, now);
        }

        // The SDK gives an empty object for arguments it cannot read, so they are looked at here.
        var broken = inputs.Values.Where(input => !IsObject(input.Json.ToString())).Select(input => input.Id).ToHashSet(StringComparer.Ordinal);
        return ToResponse(aggregator.Message(), broken, call);
    }

    private static bool IsObject(string json)
    {
        if (json.Length == 0)
        {
            return true; // no arguments
        }

        try
        {
            using var document = JsonDocument.Parse(json, new() { AllowDuplicateProperties = false });
            return document.RootElement.ValueKind == JsonValueKind.Object;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static ChatResponse ToResponse(Message message, HashSet<string> broken, LlmCall call)
    {
        call.StopReason = message.StopReason?.Raw();
        return new(new ChatMessage(ChatRole.Assistant, [.. message.Content.Select(block => ContentOf(block, broken)).OfType<AIContent>()]))
        {
            ResponseId = message.ID,
            ModelId = message.Model.Raw(),
            FinishReason = call.StopReason switch
            {
                "end_turn" or "stop_sequence" => ChatFinishReason.Stop,
                "tool_use" => ChatFinishReason.ToolCalls,
                "max_tokens" or "model_context_window_exceeded" => ChatFinishReason.Length,
                "refusal" => StopReasons.Refusal,
                { Length: > 0 } other => new ChatFinishReason(other),
                _ => null,
            },
        };
    }

    private static AIContent? ContentOf(ContentBlock block, HashSet<string> broken)
    {
        AIContent? content = block.Value switch
        {
            TextBlock { Text.Length: 0 } => null, // the API does not take an empty one back
            TextBlock text => new TextContent(text.Text),
            ThinkingBlock thinking => new TextReasoningContent(thinking.Thinking) { ProtectedData = thinking.Signature },
            RedactedThinkingBlock thinking => new TextReasoningContent("") { ProtectedData = thinking.Data },
            ToolUseBlock tool => new FunctionCallContent(
                tool.ID, tool.Name, tool.Input.ToDictionary(field => field.Key, field => (object?)field.Value, StringComparer.Ordinal))
            {
                Exception = broken.Contains(tool.ID) ? new JsonException("The arguments are not a JSON object.") : null,
            },
            _ => new AIContent(),
        };
        if (content is not null)
        {
            content.RawRepresentation = block.Json.Clone();
        }

        return content;
    }
}
