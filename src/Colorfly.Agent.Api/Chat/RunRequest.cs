using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Colorfly.Agent.Core.Runs;
using Microsoft.Net.Http.Headers;

namespace Colorfly.Agent.Api.Chat;

/// <summary>What the agent takes from a <c>RunAgentInput</c> (E03 §5.2).</summary>
internal sealed record RunRequest(string ThreadId, RunId RunId, string MessageId, UserTurn Turn)
{
    /// <summary>Fields that tried to name a tenant or a database. They were ignored.</summary>
    public IReadOnlyList<string> TenantHints { get; init; } = [];
}

/// <summary>
/// Reads the request of a run. Only the fields of <see cref="RunRequest"/> are looked at: earlier messages, state, tools,
/// context and unknown properties are ignored and go nowhere (BR-API-E03-08, BR-API-E03-16).
/// </summary>
internal static class RunRequestReader
{
    private const string IdIssue = "must be 8 to 64 characters of A-Z a-z 0-9 _ -";
    private const int MaxReferenceLength = 64;

    /// <returns>The request, or what is wrong with it.</returns>
    public static async Task<(RunRequest? Request, IReadOnlyList<FieldIssue> Issues)> ReadAsync(HttpContext http)
    {
        var headers = http.Request.GetTypedHeaders();
        if (!AcceptsEventStream(headers.Accept))
        {
            return (null, [new("Accept", "must be text/event-stream")]);
        }

        if (headers.ContentType is not { } type || !type.MediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase))
        {
            return (null, [new("Content-Type", "must be application/json")]);
        }

        var buffer = ArrayPool<byte>.Shared.Rent(ChatApiOptions.MaxBodyBytes + 1);
        try
        {
            var length = await http.Request.Body.ReadAtLeastAsync(
                buffer.AsMemory(0, ChatApiOptions.MaxBodyBytes + 1), ChatApiOptions.MaxBodyBytes + 1, throwOnEndOfStream: false, http.RequestAborted);
            if (length > ChatApiOptions.MaxBodyBytes)
            {
                return (null, [TooLarge]);
            }

            using var body = JsonDocument.Parse(buffer.AsMemory(0, length));
            return Read(body.RootElement);
        }
        catch (BadHttpRequestException ex)
        {
            // Kestrel has the same limit and refuses a larger Content-Length before anything is read.
            return (null, [ex.StatusCode == StatusCodes.Status413PayloadTooLarge ? TooLarge : NotJson]);
        }
        catch (JsonException)
        {
            return (null, [NotJson]);
        }
        catch (InvalidOperationException)
        {
            return (null, [NotJson]); // text that is not valid UTF-8 or UTF-16
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true); // the question must not turn up in another buffer
        }
    }

    private static FieldIssue TooLarge => new("body", string.Create(CultureInfo.InvariantCulture, $"max {ChatApiOptions.MaxBodyBytes} bytes"));

    private static FieldIssue NotJson => new("body", "must be valid JSON");

    private static bool AcceptsEventStream(IList<MediaTypeHeaderValue> accept) => accept.Any(
        a => a.Quality != 0 && (a.MatchesAllTypes || (a.Type.Equals("text", StringComparison.OrdinalIgnoreCase)
            && (a.MatchesAllSubTypes || a.SubType.Equals("event-stream", StringComparison.OrdinalIgnoreCase)))));

    private static (RunRequest? Request, IReadOnlyList<FieldIssue> Issues) Read(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object)
        {
            return (null, [new("body", "must be a JSON object")]);
        }

        var issues = new List<FieldIssue>();
        var threadId = ReadId(body, "threadId", "threadId", issues);
        var runId = ReadId(body, "runId", "runId", issues);
        var (messageId, text) = ReadQuestion(body, issues);
        var turn = ReadProperties(body, new UserTurn(text), issues);
        return issues.Count == 0 ? (new(threadId, new RunId(runId), messageId, turn) { TenantHints = TenantHints.Find(body) }, []) : (null, issues);
    }

    private static string ReadId(JsonElement parent, string name, string path, List<FieldIssue> issues)
    {
        if (!parent.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
        {
            issues.Add(new(path, "is required"));
            return string.Empty;
        }

        if (value.ValueKind == JsonValueKind.String && value.GetString()! is var id && ClientId.IsValid(id))
        {
            return id;
        }

        issues.Add(new(path, IdIssue));
        return string.Empty;
    }

    private static (string MessageId, string Text) ReadQuestion(JsonElement body, List<FieldIssue> issues)
    {
        if (!body.TryGetProperty("messages", out var messages) || messages.ValueKind != JsonValueKind.Array || messages.GetArrayLength() == 0)
        {
            issues.Add(new("messages", "must have at least one message"));
            return (string.Empty, string.Empty);
        }

        var last = messages.GetArrayLength() - 1;
        var path = string.Create(CultureInfo.InvariantCulture, $"messages[{last}]");
        var message = messages[last];
        if (message.ValueKind != JsonValueKind.Object || !message.TryGetProperty("role", out var role) || !IsText(role, "user"))
        {
            issues.Add(new($"{path}.role", "the last message must have the role user"));
            return (string.Empty, string.Empty);
        }

        var id = ReadId(message, "id", $"{path}.id", issues);
        var content = message.TryGetProperty("content", out var value) ? ReadContent(value, $"{path}.content", issues) : null;
        if (content is null)
        {
            if (value.ValueKind == JsonValueKind.Undefined)
            {
                issues.Add(new($"{path}.content", "is required"));
            }

            return (id, string.Empty);
        }

        var text = content.Trim().Normalize(NormalizationForm.FormC);
        if (text.Length == 0)
        {
            issues.Add(new($"{path}.content", "must not be empty"));
        }
        else if (text.EnumerateRunes().Count() > ChatApiOptions.MaxMessageChars)
        {
            issues.Add(new($"{path}.content", string.Create(CultureInfo.InvariantCulture, $"max {ChatApiOptions.MaxMessageChars} characters")));
        }

        return (id, text);
    }

    /// <summary>A text, or an array of text parts that are joined as they are (BR-API-E03-15).</summary>
    private static string? ReadContent(JsonElement content, string path, List<FieldIssue> issues)
    {
        if (content.ValueKind == JsonValueKind.String)
        {
            return content.GetString();
        }

        if (content.ValueKind != JsonValueKind.Array)
        {
            issues.Add(new(path, "must be a text or an array of text parts"));
            return null;
        }

        var text = new StringBuilder();
        foreach (var part in content.EnumerateArray())
        {
            if (part.ValueKind != JsonValueKind.Object
                || !part.TryGetProperty("type", out var type) || !IsText(type, "text")
                || !part.TryGetProperty("text", out var value) || value.ValueKind != JsonValueKind.String)
            {
                issues.Add(new(path, "only text parts are accepted"));
                return null;
            }

            text.Append(value.GetString());
        }

        return text.ToString();
    }

    private static UserTurn ReadProperties(JsonElement body, UserTurn turn, List<FieldIssue> issues)
    {
        const string Path = "forwardedProps.colorfly";
        if (!body.TryGetProperty("forwardedProps", out var forwarded) || forwarded.ValueKind != JsonValueKind.Object
            || !forwarded.TryGetProperty("colorfly", out var own) || own.ValueKind == JsonValueKind.Null)
        {
            return turn;
        }

        if (own.ValueKind != JsonValueKind.Object)
        {
            issues.Add(new(Path, "must be an object"));
            return turn;
        }

        if (TryGet(own, "inputMode", out var mode))
        {
            if (IsText(mode, "voice"))
            {
                turn = turn with { InputMode = InputMode.Voice };
            }
            else if (!IsText(mode, "text"))
            {
                issues.Add(new($"{Path}.inputMode", "must be text or voice"));
            }
        }

        if (TryGet(own, "transcriptionId", out var transcription))
        {
            turn = turn with { TranscriptionId = ReadReference(transcription, $"{Path}.transcriptionId", issues) };
        }

        if (TryGet(own, "clarification", out var clarification))
        {
            if (clarification.ValueKind == JsonValueKind.Object && TryGet(clarification, "clarificationId", out var id))
            {
                turn = turn with
                {
                    Clarification = new(
                        ReadReference(id, $"{Path}.clarification.clarificationId", issues),
                        TryGet(clarification, "optionId", out var option) ? ReadReference(option, $"{Path}.clarification.optionId", issues) : null),
                };
            }
            else
            {
                issues.Add(new($"{Path}.clarification", "must be an object with clarificationId"));
            }
        }

        if (TryGet(own, "resync", out var resync))
        {
            if (resync.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                turn = turn with { Resync = resync.GetBoolean() };
            }
            else
            {
                issues.Add(new($"{Path}.resync", "must be true or false"));
            }
        }

        return turn;
    }

    // These values reach the audit trail, so they get the characters of an id and not just a length.
    private static string ReadReference(JsonElement value, string path, List<FieldIssue> issues)
    {
        if (value.ValueKind == JsonValueKind.String && value.GetString()! is { Length: > 0 and <= MaxReferenceLength } text
            && text.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-'))
        {
            return text;
        }

        issues.Add(new(path, "must be 1 to 64 characters of A-Z a-z 0-9 _ -"));
        return string.Empty;
    }

    // Null and missing mean the same.
    private static bool TryGet(JsonElement parent, string name, out JsonElement value) =>
        parent.TryGetProperty(name, out value) && value.ValueKind != JsonValueKind.Null;

    private static bool IsText(JsonElement value, string expected) => value.ValueKind == JsonValueKind.String && value.ValueEquals(expected);
}
