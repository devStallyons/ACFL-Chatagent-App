using System.Text;
using System.Text.Json.Serialization;
using Colorfly.Agent.Core.Voice;
using Colorfly.Agent.Infrastructure.Voice;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;

namespace Colorfly.Agent.Api.Chat;

/// <summary>
/// <c>POST /v1/voice/transcriptions</c> (E12 §5.1, UC-VOX-01): a clip in, an editable transcript out, and no run. The app
/// puts the text in the input box; only the user's Send starts a normal run with <c>inputMode</c> voice (FR-VOX-005).
/// </summary>
internal static class VoiceEndpoints
{
    public const string Transcribe = "transcribeVoice";

    /// <summary>The largest clip and room for the other parts and the multipart framing; more is refused unread.</summary>
    public const int MaxBodyBytes = VoiceOptions.MaxBytesLimit + 65_536;

    private const int MaxFieldChars = 128;

    private static readonly ApiError VoiceDisabled = new(StatusCodes.Status403Forbidden, "VOICE_DISABLED", "Voice input is not available for your company. Please type your question.");

    public static void MapVoice(this IEndpointRouteBuilder endpoints) =>
        endpoints.MapPost("/voice/transcriptions", TranscribeAsync)
            .WithMetadata(new RequestSizeLimitAttribute(MaxBodyBytes))
            .WithName(Transcribe)
            .WithTags("Voice")
            .WithSummary("Transcribe a short voice clip into editable text")
            .WithDescription("Starts no run: show the text in the input box and send it as a normal run with forwardedProps.colorfly.inputMode = voice after the user taps Send. Clips: m4a (AAC), ogg or webm (Opus), wav (PCM), mp3; at most 2,097,152 bytes and 30 s; the format is read from the bytes. 400 VALIDATION_FAILED names the field audio with missing, unsupported_format, too_large, too_long or too_short; 403 VOICE_DISABLED when voice is off for the tenant; 503 STT_UNAVAILABLE asks the user to type. 429 has a Retry-After header.")
            .Produces<TranscriptBody>(StatusCodes.Status200OK)
            .ProducesErrors(400, 401, 403, 429, 500, 503);

    private static async Task TranscribeAsync(
        HttpContext http, IVoiceTranscriber voice, IOptionsMonitor<VoiceOptions> options, RateLimits limits, SecurityEvents events, ChatTelemetry telemetry)
    {
        var caller = http.GetCaller();
        if (!voice.IsEnabled(caller))
        {
            await VoiceDisabled.WriteAsync(http);
            return;
        }

        var settings = options.CurrentValue;
        if (limits.TryTranscribe(caller, settings.RateLimit.PerUserPerMinute, settings.RateLimit.PerTenantPerMinute) is { } hit)
        {
            await RunEndpoints.RefuseAsync(http, caller, hit, events, telemetry);
            return;
        }

        var (upload, issues) = await ReadAsync(http, settings.MaxBytes);
        if (upload is null)
        {
            await ApiError.Invalid(issues).WriteAsync(http);
            return;
        }

        VoiceOutcome outcome;
        try
        {
            outcome = await voice.TranscribeAsync(caller, upload, http.RequestAborted);
        }
        finally
        {
            // The only copy of the clip: released and overwritten now (BR-VOX-E12-05).
            if (System.Runtime.InteropServices.MemoryMarshal.TryGetArray(upload.Audio, out var bytes))
            {
                Array.Clear(bytes.Array!, bytes.Offset, bytes.Count);
            }
        }

        switch (outcome.Status)
        {
            case VoiceStatus.Rejected:
                await (ApiError.Invalid(new FieldIssue("audio", outcome.Problem!)) with { AuditId = outcome.AuditId }).WriteAsync(http);
                return;
            case VoiceStatus.Unavailable:
                await new ApiError(StatusCodes.Status503ServiceUnavailable, "STT_UNAVAILABLE", "Voice is unavailable; please type.") { AuditId = outcome.AuditId }.WriteAsync(http);
                return;
        }

        http.Response.Headers.CacheControl = "no-store";
        await http.Response.WriteAsJsonAsync(
            new TranscriptBody(
                outcome.TranscriptionId.ToString("D"), outcome.Text, outcome.Language, outcome.CodeMix, outcome.Confidence, outcome.LowConfidence, outcome.DurationMs)
            {
                Words = outcome.Words?.Select(w => new WordBody(w.Text, w.StartMs, w.EndMs, w.Confidence)).ToList(),
                Message = outcome.Message,
            },
            http.RequestAborted);
    }

    /// <summary>
    /// Reads the parts one by one without a temporary file, as <c>ReadFormAsync</c> would write one (BR-VOX-E12-05). The
    /// clip is cut off one byte past the limit. Unknown parts are skipped.
    /// </summary>
    private static async Task<(VoiceUpload? Upload, IReadOnlyList<FieldIssue> Issues)> ReadAsync(HttpContext http, int maxBytes)
    {
        if (http.Request.ContentLength > MaxBodyBytes)
        {
            return (new VoiceUpload(ReadOnlyMemory<byte>.Empty, http.Request.ContentLength.Value, LanguageModes.Auto, null, AudioProblems.TooLarge), []);
        }

        if (!MediaTypeHeaderValue.TryParse(http.Request.ContentType, out var type) || !type.MediaType.Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase)
            || HeaderUtilities.RemoveQuotes(type.Boundary).Value is not { Length: > 0 and <= 200 } boundary)
        {
            return (null, [new("Content-Type", "must be multipart/form-data")]);
        }

        byte[]? audio = null;
        long size = 0;
        var tooLarge = false;
        string? hint = null;
        string? threadId = null;
        try
        {
            var reader = new MultipartReader(boundary, http.Request.Body) { HeadersLengthLimit = 8_192 };
            while (await reader.ReadNextSectionAsync(http.RequestAborted) is { } section)
            {
                var name = ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var disposition)
                    ? HeaderUtilities.RemoveQuotes(disposition.Name).Value : null;
                switch (name)
                {
                    case "audio" when audio is null && !tooLarge:
                        (audio, size) = await ReadBytesAsync(section.Body, maxBytes, http.RequestAborted);
                        tooLarge = audio is null;
                        break;
                    case "languageHint":
                        hint = await ReadTextAsync(section.Body, http.RequestAborted);
                        break;
                    case "threadId":
                        threadId = await ReadTextAsync(section.Body, http.RequestAborted);
                        break;
                    default:
                        await section.Body.CopyToAsync(Stream.Null, http.RequestAborted);
                        break;
                }
            }
        }
        catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            return (new VoiceUpload(ReadOnlyMemory<byte>.Empty, MaxBodyBytes, LanguageModes.Auto, null, AudioProblems.TooLarge), []);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or BadHttpRequestException)
        {
            return (null, [new("body", "must be valid multipart/form-data")]);
        }

        var issues = new List<FieldIssue>();
        var mode = string.IsNullOrWhiteSpace(hint) ? LanguageModes.Auto : hint.Trim();
        if (!LanguageModes.IsValid(mode))
        {
            issues.Add(new("languageHint", "must be auto, en-IN or hi-IN"));
        }

        if (threadId is not null && (threadId.Length is < 8 or > 64 || !threadId.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-')))
        {
            issues.Add(new("threadId", "must be 8 to 64 characters of A-Z a-z 0-9 _ -"));
        }

        if (issues.Count > 0)
        {
            return (null, issues);
        }

        return tooLarge ? (new VoiceUpload(ReadOnlyMemory<byte>.Empty, size, mode, threadId, AudioProblems.TooLarge), [])
            : audio is null || audio.Length == 0 ? (new VoiceUpload(ReadOnlyMemory<byte>.Empty, 0, mode, threadId, AudioProblems.Missing), [])
            : (new VoiceUpload(audio, audio.Length, mode, threadId), []);
    }

    /// <summary>The bytes of a part, or null with the bytes seen when there are more than <paramref name="max"/>.</summary>
    private static async Task<(byte[]? Bytes, long Size)> ReadBytesAsync(Stream body, int max, CancellationToken ct)
    {
        var buffer = new byte[max + 1];
        var length = 0;
        int read;
        while (length < buffer.Length && (read = await body.ReadAsync(buffer.AsMemory(length), ct)) > 0)
        {
            length += read;
        }

        if (length > max)
        {
            Array.Clear(buffer);
            long rest = 0;
            var scratch = new byte[16_384];
            while ((read = await body.ReadAsync(scratch, ct)) > 0)
            {
                rest += read;
            }

            return (null, length + rest);
        }

        var exact = buffer.AsSpan(0, length).ToArray();
        Array.Clear(buffer);
        return (exact, length);
    }

    private static async Task<string> ReadTextAsync(Stream body, CancellationToken ct)
    {
        using var reader = new StreamReader(body, Encoding.UTF8);
        var buffer = new char[MaxFieldChars + 1];
        var length = await reader.ReadBlockAsync(buffer.AsMemory(), ct);
        await body.CopyToAsync(Stream.Null, ct);
        return new string(buffer, 0, Math.Min(length, MaxFieldChars + 1));
    }

    /// <summary>The transcript. Nothing of it is stored.</summary>
    /// <param name="TranscriptionId">Send it with the run as <c>forwardedProps.colorfly.transcriptionId</c>; for the audit trail only.</param>
    /// <param name="Text">Trimmed, NFC, at most 2,000 characters; empty when nothing was heard.</param>
    /// <param name="Language"><c>en-IN</c>, <c>hi-IN</c> or null.</param>
    /// <param name="CodeMix">Hindi and English mixed (Hinglish).</param>
    /// <param name="Confidence">0-1, or null when the vendor gives none.</param>
    /// <param name="LowConfidence">The app may ask the user to check the text.</param>
    /// <param name="DurationMs">Length of the clip.</param>
    internal sealed record TranscriptBody(string TranscriptionId, string Text, string? Language, bool CodeMix, double? Confidence, bool LowConfidence, int DurationMs)
    {
        /// <summary>Word timings, when the vendor gives them.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public IReadOnlyList<WordBody>? Words { get; init; }

        /// <summary>A text to show when nothing was heard.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Message { get; init; }
    }

    internal sealed record WordBody(string Text, int StartMs, int EndMs, double? Confidence);
}
