using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using Colorfly.Agent.Core.Voice;
using Microsoft.Extensions.Options;

namespace Colorfly.Agent.Infrastructure.Voice;

/// <summary>The HTTP stack of the STT vendors; tests replace it with an in-process fake. Nothing else reaches a vendor.</summary>
internal sealed class VoiceTransport(HttpMessageHandler handler)
{
    public HttpMessageHandler Handler { get; } = handler;
}

/// <summary>
/// What the three HTTP adapters share: one multipart POST, and the mapping of its failures to <see cref="SttException"/>
/// (timeout, 429 and 5xx are transient). Nothing of the request or the answer is logged here.
/// </summary>
internal abstract class HttpSpeechToText : ISpeechToText, IDisposable
{
    private readonly HttpClient http;

    protected HttpSpeechToText(VoiceTransport transport, IOptionsMonitor<VoiceOptions> options)
    {
        ArgumentNullException.ThrowIfNull(transport);
        Options = options;
        http = new HttpClient(transport.Handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan }; // the service sets the time
    }

    public abstract string ProviderId { get; }

    public abstract string ModelId { get; }

    public abstract SttCapabilities Capabilities { get; }

    protected IOptionsMonitor<VoiceOptions> Options { get; }

    public abstract Task<SttResult> TranscribeAsync(SttRequest request, CancellationToken ct);

    public void Dispose() => http.Dispose();

    /// <summary>The clip as a file part. The name says only the format.</summary>
    protected static StreamContent FilePart(SttRequest request)
    {
        var file = new StreamContent(request.Audio);
        file.Headers.ContentType = new MediaTypeHeaderValue(AudioFormats.MimeOf(request.Format));
        return file;
    }

    protected static string FileName(SttRequest request) => "audio." + AudioFormats.NameOf(request.Format);

    /// <exception cref="SttException">No answer, or one that is not a JSON object with status 2xx.</exception>
    protected async Task<(JsonObject Body, TimeSpan Latency)> PostAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, ct);
        }
        catch (HttpRequestException ex)
        {
            throw new SttException(SttFailure.Transient, $"The vendor cannot be reached: {ex.HttpRequestError}.");
        }

        using (response)
        {
            var status = (int)response.StatusCode;
            if (response.StatusCode == HttpStatusCode.TooManyRequests || status >= 500)
            {
                throw new SttException(SttFailure.Transient, string.Create(CultureInfo.InvariantCulture, $"The vendor answered {status}."), status);
            }

            if (!response.IsSuccessStatusCode)
            {
                throw new SttException(SttFailure.Permanent, string.Create(CultureInfo.InvariantCulture, $"The vendor refused the request with {status}."), status);
            }

            try
            {
                if (JsonNode.Parse(await response.Content.ReadAsStringAsync(ct)) is JsonObject body)
                {
                    return (body, watch.Elapsed);
                }
            }
            catch (JsonException)
            {
                // an HTML page of a proxy, for example
            }

            throw new SttException(SttFailure.Permanent, "The vendor's answer is not a JSON object.");
        }
    }

    protected static string? Text(JsonNode? node) => node?.GetValueKind() == JsonValueKind.String ? node.GetValue<string>() : null;

    protected static double? Number(JsonNode? node) => node?.GetValueKind() == JsonValueKind.Number ? node.GetValue<double>() : null;
}

/// <summary>
/// Sarvam speech-to-text, the default vendor pending the bake-off (FR-VOX-002, [DR-0040]): one multipart POST with the
/// file, the model and the mode, and the key in <c>api-subscription-key</c> [S172]. Field names follow the vendor's REST
/// documentation as known at build; re-check them with the first key (TC-VOX-010). Vocabulary hints are not sent until
/// the vendor's support is verified [DR-0141].
/// </summary>
internal sealed class SarvamSpeechToText(VoiceTransport transport, IOptionsMonitor<VoiceOptions> options) : HttpSpeechToText(transport, options)
{
    public override string ProviderId => SpeechProviderIds.Sarvam;

    public override string ModelId => Options.CurrentValue.Sarvam.Model;

    public override SttCapabilities Capabilities { get; } = new(SupportsHints: false, MaxHints: 0, SupportsCodeMix: true, AudioFormats.All, ReturnsConfidence: false);

    public override async Task<SttResult> TranscribeAsync(SttRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var settings = Options.CurrentValue.Sarvam;
        if (string.IsNullOrWhiteSpace(settings.ApiKey))
        {
            throw new SttException(SttFailure.NotConfigured, "Colorfly:Voice:Sarvam:ApiKey is not set.");
        }

        var auto = request.LanguageMode == LanguageModes.Auto;
        using var form = new MultipartFormDataContent
        {
            { FilePart(request), "file", FileName(request) },
            { new StringContent(settings.Model), "model" },
            { new StringContent(auto ? settings.Mode : "transcribe"), "mode" },
            { new StringContent(auto ? "unknown" : request.LanguageMode), "language_code" },
        };
        using var message = new HttpRequestMessage(HttpMethod.Post, settings.Endpoint) { Content = form };
        message.Headers.TryAddWithoutValidation("api-subscription-key", settings.ApiKey);
        var (body, latency) = await PostAsync(message, ct);
        var text = Text(body["transcript"]) ?? throw new SttException(SttFailure.Permanent, "The answer has no transcript.");
        var language = Text(body["language_code"]) ?? (auto ? null : request.LanguageMode);
        return new(text, language, Confidence: null, Words: null, VendorCodeMix: false, latency);
    }
}

/// <summary>
/// Azure AI Speech in Central India, the alternative vendor (FR-VOX-002): the fast-transcription REST API, one multipart
/// POST with the clip and a definition. <c>auto</c> sends both candidate locales for language identification, a fixed
/// hint one locale, and hints go as the phrase list [S169] (TC-VOX-011).
/// </summary>
internal sealed class AzureSpeechToText(VoiceTransport transport, IOptionsMonitor<VoiceOptions> options) : HttpSpeechToText(transport, options)
{
    public override string ProviderId => SpeechProviderIds.Azure;

    public override string ModelId => "fast-transcription/" + Options.CurrentValue.Azure.ApiVersion;

    public override SttCapabilities Capabilities => new(
        SupportsHints: Options.CurrentValue.Azure.MaxPhrases > 0, Options.CurrentValue.Azure.MaxPhrases, SupportsCodeMix: false, AudioFormats.All, ReturnsConfidence: true);

    public override async Task<SttResult> TranscribeAsync(SttRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var settings = Options.CurrentValue.Azure;
        if (string.IsNullOrWhiteSpace(settings.Key))
        {
            throw new SttException(SttFailure.NotConfigured, "Colorfly:Voice:Azure:Key is not set.");
        }

        var definition = new JsonObject
        {
            ["locales"] = request.LanguageMode == LanguageModes.Auto
                ? new JsonArray(LanguageModes.English, LanguageModes.Hindi)
                : new JsonArray(request.LanguageMode),
        };
        if (request.Hints.Count > 0 && settings.MaxPhrases > 0)
        {
            definition["phraseList"] = new JsonObject { ["phrases"] = new JsonArray([.. request.Hints.Take(settings.MaxPhrases).Select(hint => (JsonNode)hint)]) };
        }

        using var form = new MultipartFormDataContent
        {
            { FilePart(request), "audio", FileName(request) },
            { new StringContent(definition.ToJsonString(), System.Text.Encoding.UTF8, "application/json"), "definition" },
        };
        var url = $"{settings.BaseUrl}/speechtotext/transcriptions:transcribe?api-version={Uri.EscapeDataString(settings.ApiVersion)}";
        using var message = new HttpRequestMessage(HttpMethod.Post, url) { Content = form };
        message.Headers.TryAddWithoutValidation("Ocp-Apim-Subscription-Key", settings.Key);
        var (body, latency) = await PostAsync(message, ct);

        var combined = body["combinedPhrases"] as JsonArray;
        var phrases = (body["phrases"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        if (combined is null && phrases.Count == 0 && body["durationMilliseconds"] is null)
        {
            throw new SttException(SttFailure.Permanent, "The answer has no phrases.");
        }

        var text = string.Join(' ', (combined ?? []).Select(phrase => Text(phrase?["text"])).OfType<string>());
        var language = phrases.Select(phrase => Text(phrase["locale"])).OfType<string>()
            .GroupBy(locale => locale, StringComparer.OrdinalIgnoreCase).OrderByDescending(group => group.Count()).Select(group => group.Key).FirstOrDefault()
            ?? (request.LanguageMode == LanguageModes.Auto ? null : request.LanguageMode);
        var confidences = phrases.Select(phrase => Number(phrase["confidence"])).OfType<double>().ToList();
        var words = phrases.SelectMany(phrase => (phrase["words"] as JsonArray ?? []).OfType<JsonObject>())
            .Select(word => (Text: Text(word["text"]), Start: Number(word["offsetMilliseconds"]), Length: Number(word["durationMilliseconds"]), Confidence: Number(word["confidence"])))
            .Where(word => word.Text is not null && word.Start is not null)
            .Select(word => new SttWord(word.Text!, (int)word.Start!.Value, (int)(word.Start.Value + (word.Length ?? 0)), word.Confidence))
            .ToList();
        return new(text, language, confidences.Count > 0 ? confidences.Average() : null, words.Count > 0 ? words : null, VendorCodeMix: false, latency);
    }
}

/// <summary>
/// Development only: any server with the OpenAI transcription API, such as a local Whisper container, so voice can be
/// tried without a vendor key. Options validation refuses it outside Development.
/// </summary>
internal sealed class OpenAiCompatibleSpeechToText(VoiceTransport transport, IOptionsMonitor<VoiceOptions> options) : HttpSpeechToText(transport, options)
{
    public override string ProviderId => SpeechProviderIds.OpenAiCompatible;

    public override string ModelId => Options.CurrentValue.OpenAiCompatible.Model;

    public override SttCapabilities Capabilities { get; } = new(SupportsHints: false, MaxHints: 0, SupportsCodeMix: false, AudioFormats.All, ReturnsConfidence: false);

    public override async Task<SttResult> TranscribeAsync(SttRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var settings = Options.CurrentValue.OpenAiCompatible;
        using var form = new MultipartFormDataContent
        {
            { FilePart(request), "file", FileName(request) },
            { new StringContent(settings.Model), "model" },
            { new StringContent("json"), "response_format" },
        };
        if (request.LanguageMode != LanguageModes.Auto)
        {
            form.Add(new StringContent(request.LanguageMode[..2]), "language"); // ISO 639-1
        }

        using var message = new HttpRequestMessage(HttpMethod.Post, $"{settings.BaseUrl.TrimEnd('/')}/v1/audio/transcriptions") { Content = form };
        if (!string.IsNullOrWhiteSpace(settings.ApiKey))
        {
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.ApiKey);
        }

        var (body, latency) = await PostAsync(message, ct);
        var text = Text(body["text"]) ?? throw new SttException(SttFailure.Permanent, "The answer has no text.");
        return new(text, Text(body["language"]) ?? (request.LanguageMode == LanguageModes.Auto ? null : request.LanguageMode), null, null, VendorCodeMix: false, latency);
    }
}

/// <summary>
/// In process, for CI and the Docker dev stack without vendor keys (NFR-PORT-002): the same transcript for every clip.
/// Options validation refuses it in Production.
/// </summary>
internal sealed class FakeSpeechToText(IOptionsMonitor<VoiceOptions> options) : ISpeechToText
{
    public string ProviderId => SpeechProviderIds.Fake;

    public string ModelId => SpeechProviderIds.Fake;

    public SttCapabilities Capabilities { get; } = new(SupportsHints: true, MaxHints: 500, SupportsCodeMix: true, AudioFormats.All, ReturnsConfidence: true);

    public Task<SttResult> TranscribeAsync(SttRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var fake = options.CurrentValue.Fake;
        var language = request.LanguageMode == LanguageModes.Auto ? fake.Language : request.LanguageMode;
        return Task.FromResult(new SttResult(fake.Transcript, language, fake.Confidence, null, VendorCodeMix: false, TimeSpan.Zero));
    }
}
