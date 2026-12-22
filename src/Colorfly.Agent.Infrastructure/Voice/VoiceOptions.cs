using System.Globalization;
using Colorfly.Agent.Core.Voice;
using Microsoft.Extensions.Options;

namespace Colorfly.Agent.Infrastructure.Voice;

/// <summary>Values of <c>Colorfly:Voice:Provider</c>.</summary>
public static class SpeechProviderIds
{
    public const string Sarvam = "sarvam";
    public const string Azure = "azure";
    public const string Fake = "fake";

    /// <summary>A local Whisper server with the OpenAI API, for development only.</summary>
    public const string OpenAiCompatible = "openaicompatible";
}

/// <summary>
/// Section <c>Colorfly:Voice</c> (E12 §7.1). Under <c>Colorfly:</c> like every setting that may come from a secret file,
/// so the keys are <c>Colorfly__Voice__Sarvam__ApiKey</c> and <c>Colorfly__Voice__Azure__Key</c>.
/// </summary>
public sealed class VoiceOptions
{
    public const string Section = "Colorfly:Voice";

    /// <summary>The largest clip the setting may allow [DR-0087].</summary>
    public const int MaxBytesLimit = 2_097_152;

    /// <summary>Global switch; off, every upload gets 403 VOICE_DISABLED.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// <c>sarvam</c>, <c>azure</c>, <c>fake</c> (not in Production) or <c>openaicompatible</c> (Development only). Null:
    /// <c>fake</c> in Development, else <c>sarvam</c>. Read for every upload, so a reload switches the vendor.
    /// </summary>
    public string? Provider { get; set; }

    public int MaxBytes { get; set; } = MaxBytesLimit;

    /// <summary>5-30.</summary>
    public int MaxDurationSeconds { get; set; } = 30;

    /// <summary>Container rounding allowed above the maximum [ASSUMPTION, BR-VOX-E12-01].</summary>
    public int DurationToleranceMs { get; set; } = 500;

    public int MinDurationMs { get; set; } = 300;

    /// <summary>A subset of <c>m4a,ogg,webm,wav,mp3</c>; a format the vendor refuses is taken out here [DR-0140].</summary>
    public string AllowedFormats { get; set; } = "m4a,ogg,webm,wav,mp3";

    /// <summary>All attempts together (BR-VOX-E12-06).</summary>
    public int TimeoutSeconds { get; set; } = 10;

    public int AttemptTimeoutSeconds { get; set; } = 8;

    /// <summary>Wait before the one retry.</summary>
    public int RetryDelayMs { get; set; } = 500;

    public double LowConfidenceThreshold { get; set; } = 0.6;

    public RateLimitOptions RateLimit { get; set; } = new();

    public BreakerOptions Breaker { get; set; } = new();

    /// <summary>
    /// Where an adapter would put a temporary audio file (a tmpfs in the image). None does; the purge deletes anything in
    /// it older than <see cref="AudioMaxAgeHours"/> as a backstop (BR-VOX-E12-05).
    /// </summary>
    public string TempPath { get; set; } = Path.Combine(Path.GetTempPath(), "colorfly-voice");

    public int AudioMaxAgeHours { get; set; } = 24;

    /// <summary>How often the purge runs.</summary>
    public int PurgeMinutes { get; set; } = 60;

    /// <summary>Days a <c>voice_transcription</c> row is kept [ASSUMPTION].</summary>
    public int RetentionDays { get; set; } = 365;

    public SarvamOptions Sarvam { get; set; } = new();

    public AzureOptions Azure { get; set; } = new();

    public OpenAiCompatibleOptions OpenAiCompatible { get; set; } = new();

    public FakeOptions Fake { get; set; } = new();

    public HintOptions Hints { get; set; } = new();

    public IReadOnlyList<AudioFormat> Formats =>
        [.. AllowedFormats.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(AudioFormats.Parse).OfType<AudioFormat>().Distinct()];

    /// <summary>The provider in use, lower case.</summary>
    public string ProviderIn(bool development) => Provider is { Length: > 0 } provider ? provider.Trim().ToLowerInvariant() : development ? SpeechProviderIds.Fake : SpeechProviderIds.Sarvam;

    public sealed class RateLimitOptions
    {
        public int PerUserPerMinute { get; set; } = 10;

        public int PerTenantPerMinute { get; set; } = 60;
    }

    public sealed class BreakerOptions
    {
        public int Failures { get; set; } = 5;

        public int OpenSeconds { get; set; } = 60;
    }

    public sealed class SarvamOptions
    {
        /// <summary>The REST endpoint of Sarvam speech-to-text [S172]; HTTPS only. Re-check at build.</summary>
        public string Endpoint { get; set; } = "https://api.sarvam.ai/speech-to-text";

        public string Model { get; set; } = "saaras:v4";

        /// <summary>Mode for <c>auto</c>: Hindi words in Devanagari, English words in Latin script [S172].</summary>
        public string Mode { get; set; } = "codemix";

        /// <summary>Secret: header <c>api-subscription-key</c>.</summary>
        public string? ApiKey { get; set; }

        /// <summary>INR per minute of audio [S126], for the bake-off.</summary>
        public decimal PricePerMinute { get; set; } = 0.49m;
    }

    public sealed class AzureOptions
    {
        public string Region { get; set; } = "centralindia";

        /// <summary>Null: <c>https://{Region}.api.cognitive.microsoft.com</c>. HTTPS only.</summary>
        public string? Endpoint { get; set; }

        /// <summary>API version of fast transcription.</summary>
        public string ApiVersion { get; set; } = "2024-11-15";

        /// <summary>Secret: header <c>Ocp-Apim-Subscription-Key</c>.</summary>
        public string? Key { get; set; }

        /// <summary>Phrase-list size [ASSUMPTION, UC-VOX-03].</summary>
        public int MaxPhrases { get; set; } = 500;

        /// <summary>INR per minute of audio [S167]; 0 until the price is known.</summary>
        public decimal PricePerMinute { get; set; }

        public string BaseUrl => (Endpoint is { Length: > 0 } endpoint ? endpoint : $"https://{Region}.api.cognitive.microsoft.com").TrimEnd('/');
    }

    public sealed class OpenAiCompatibleOptions
    {
        /// <summary>A Whisper server with <c>POST /v1/audio/transcriptions</c>, such as a local Speaches container.</summary>
        public string BaseUrl { get; set; } = "http://localhost:8000";

        public string Model { get; set; } = "Systran/faster-whisper-small";

        /// <summary>Optional bearer token.</summary>
        public string? ApiKey { get; set; }
    }

    /// <summary>Vocabulary hints (E12 §7, UC-VOX-03).</summary>
    public sealed class HintOptions
    {
        /// <summary>Names in a tenant's list, 1-5,000; null: the largest list an adapter takes.</summary>
        public int? MaxTerms { get; set; }
    }

    public sealed class FakeOptions
    {
        /// <summary>The one transcript of every clip.</summary>
        public string Transcript { get; set; } = "Show the activation of my area for this month";

        public string Language { get; set; } = LanguageModes.English;

        public double Confidence { get; set; } = 0.95;
    }
}

/// <param name="IsDevelopment">Whether the host runs in Development.</param>
/// <param name="IsProduction">Whether it runs in Production.</param>
internal sealed record VoiceEnvironment(bool IsDevelopment, bool IsProduction)
{
    public static VoiceEnvironment Of(string? name) => new(
        string.Equals(name, "Development", StringComparison.OrdinalIgnoreCase),
        string.IsNullOrEmpty(name) || string.Equals(name, "Production", StringComparison.OrdinalIgnoreCase));
}

internal sealed class VoiceOptionsValidator(VoiceEnvironment environment) : IValidateOptions<VoiceOptions>
{
    public ValidateOptionsResult Validate(string? name, VoiceOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var problems = new List<string>();
        const string S = VoiceOptions.Section;
        var provider = options.ProviderIn(environment.IsDevelopment);
        if (provider is not (SpeechProviderIds.Sarvam or SpeechProviderIds.Azure or SpeechProviderIds.Fake or SpeechProviderIds.OpenAiCompatible))
        {
            problems.Add($"{S}:Provider must be sarvam, azure, fake or openaicompatible.");
        }

        if (provider == SpeechProviderIds.Fake && environment.IsProduction)
        {
            problems.Add($"{S}:Provider fake is for development and CI only.");
        }

        if (provider == SpeechProviderIds.OpenAiCompatible && !environment.IsDevelopment)
        {
            problems.Add($"{S}:Provider openaicompatible is for development only.");
        }

        Range(problems, $"{S}:MaxBytes", options.MaxBytes, 1_024, VoiceOptions.MaxBytesLimit);
        Range(problems, $"{S}:MaxDurationSeconds", options.MaxDurationSeconds, 5, 30);
        Range(problems, $"{S}:DurationToleranceMs", options.DurationToleranceMs, 0, 1_000);
        Range(problems, $"{S}:MinDurationMs", options.MinDurationMs, 0, 5_000);
        Range(problems, $"{S}:TimeoutSeconds", options.TimeoutSeconds, 1, 60);
        Range(problems, $"{S}:AttemptTimeoutSeconds", options.AttemptTimeoutSeconds, 1, options.TimeoutSeconds);
        Range(problems, $"{S}:RetryDelayMs", options.RetryDelayMs, 0, 5_000);
        Range(problems, $"{S}:RateLimit:PerUserPerMinute", options.RateLimit.PerUserPerMinute, 1, 1_000);
        Range(problems, $"{S}:RateLimit:PerTenantPerMinute", options.RateLimit.PerTenantPerMinute, 1, 10_000);
        Range(problems, $"{S}:Breaker:Failures", options.Breaker.Failures, 1, 100);
        Range(problems, $"{S}:Breaker:OpenSeconds", options.Breaker.OpenSeconds, 1, 3_600);
        Range(problems, $"{S}:AudioMaxAgeHours", options.AudioMaxAgeHours, 1, 24);
        Range(problems, $"{S}:PurgeMinutes", options.PurgeMinutes, 1, 1_440);
        Range(problems, $"{S}:RetentionDays", options.RetentionDays, 1, 3_650);
        if (options.Hints.MaxTerms is { } maxTerms)
        {
            Range(problems, $"{S}:Hints:MaxTerms", maxTerms, 1, 5_000);
        }
        Range(problems, $"{S}:Azure:MaxPhrases", options.Azure.MaxPhrases, 0, 500);
        if (options.LowConfidenceThreshold is < 0 or > 1 || double.IsNaN(options.LowConfidenceThreshold))
        {
            problems.Add($"{S}:LowConfidenceThreshold must be 0 to 1.");
        }

        var formats = options.AllowedFormats.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (formats.Length == 0 || formats.Any(format => AudioFormats.Parse(format) is null))
        {
            problems.Add($"{S}:AllowedFormats must be a list out of m4a, ogg, webm, wav, mp3.");
        }

        if (!IsHttps(options.Sarvam.Endpoint))
        {
            problems.Add($"{S}:Sarvam:Endpoint must be an absolute https address.");
        }

        if (!IsHttps(options.Azure.BaseUrl))
        {
            problems.Add($"{S}:Azure:Endpoint must be an absolute https address.");
        }

        if (string.IsNullOrWhiteSpace(options.Sarvam.Model) || string.IsNullOrWhiteSpace(options.Sarvam.Mode))
        {
            problems.Add($"{S}:Sarvam:Model and Mode must not be empty.");
        }

        if (!Uri.TryCreate(options.OpenAiCompatible.BaseUrl, UriKind.Absolute, out var local) || local.Scheme is not ("http" or "https"))
        {
            problems.Add($"{S}:OpenAiCompatible:BaseUrl must be an absolute http or https address.");
        }

        return problems.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(problems);
    }

    private static bool IsHttps(string? url) => Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps;

    private static void Range(List<string> problems, string setting, int value, int min, int max)
    {
        if (value < min || value > max)
        {
            problems.Add(string.Create(CultureInfo.InvariantCulture, $"{setting} must be {min} to {max}."));
        }
    }
}
