namespace Colorfly.Agent.Core.Voice;

/// <summary>The containers of BR-VOX-E12-01 [DR-0087].</summary>
public enum AudioFormat
{
    M4a,
    Ogg,
    Webm,
    Wav,
    Mp3,
}

public static class AudioFormats
{
    public static IReadOnlyList<AudioFormat> All { get; } = [AudioFormat.M4a, AudioFormat.Ogg, AudioFormat.Webm, AudioFormat.Wav, AudioFormat.Mp3];

    /// <summary>As in the settings and in <c>voice_transcription.format</c>: <c>m4a</c>, <c>ogg</c>, <c>webm</c>, <c>wav</c>, <c>mp3</c>.</summary>
    public static string NameOf(AudioFormat format) => format switch
    {
        AudioFormat.M4a => "m4a",
        AudioFormat.Ogg => "ogg",
        AudioFormat.Webm => "webm",
        AudioFormat.Wav => "wav",
        _ => "mp3",
    };

    public static AudioFormat? Parse(string? name) => All.Cast<AudioFormat?>().FirstOrDefault(f => string.Equals(NameOf(f!.Value), name?.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>The media type a vendor is told; the one the app declared is never used (BR-VOX-E12-02).</summary>
    public static string MimeOf(AudioFormat format) => format switch
    {
        AudioFormat.M4a => "audio/mp4",
        AudioFormat.Ogg => "audio/ogg",
        AudioFormat.Webm => "audio/webm",
        AudioFormat.Wav => "audio/wav",
        _ => "audio/mpeg",
    };
}

/// <summary>The language modes of BR-VOX-E12-03: <c>auto</c> (code-mix), <c>en-IN</c>, <c>hi-IN</c> [DR-0041].</summary>
public static class LanguageModes
{
    public const string Auto = "auto";
    public const string English = "en-IN";
    public const string Hindi = "hi-IN";

    public static IReadOnlyList<string> All { get; } = [Auto, English, Hindi];

    public static bool IsValid(string? mode) => mode is Auto or English or Hindi;

    /// <summary>A vendor's BCP-47 code as <c>en-IN</c> or <c>hi-IN</c>; null for anything else (BR-VOX-E12-04).</summary>
    public static string? LabelOf(string? vendorCode) => vendorCode?.Trim().ToUpperInvariant() switch
    {
        null or "" => null,
        var code when code == "EN" || code.StartsWith("EN-", StringComparison.Ordinal) => English,
        var code when code == "HI" || code.StartsWith("HI-", StringComparison.Ordinal) => Hindi,
        _ => null,
    };
}

/// <param name="SupportsHints">Whether vocabulary hints are sent (FR-VOX-004).</param>
/// <param name="MaxHints">At most this many.</param>
/// <param name="SupportsCodeMix">Whether the vendor has a code-mix output.</param>
/// <param name="AcceptedFormats">The containers the vendor takes.</param>
/// <param name="ReturnsConfidence">Whether a confidence comes back.</param>
public sealed record SttCapabilities(bool SupportsHints, int MaxHints, bool SupportsCodeMix, IReadOnlyList<AudioFormat> AcceptedFormats, bool ReturnsConfidence);

/// <param name="Audio">The clip, in memory only (BR-VOX-E12-05).</param>
/// <param name="Format">Detected by its bytes.</param>
/// <param name="Duration">Read from the container.</param>
/// <param name="LanguageMode">One of <see cref="LanguageModes"/>.</param>
/// <param name="Hints">Vocabulary of the caller's tenant only (BR-VOX-E12-10); empty when the adapter takes none.</param>
public sealed record SttRequest(Stream Audio, AudioFormat Format, TimeSpan Duration, string LanguageMode, IReadOnlyList<string> Hints);

/// <param name="Text">As the vendor returned it; the service cleans it.</param>
/// <param name="LanguageCode">BCP-47 code the vendor detected or was given.</param>
/// <param name="Confidence">0-1, or null when the vendor gives none.</param>
/// <param name="Words">Word timings when the vendor gives them.</param>
/// <param name="VendorCodeMix">The vendor says the speech is code-mixed.</param>
/// <param name="VendorLatency">Time of the call.</param>
public sealed record SttResult(string Text, string? LanguageCode, double? Confidence, IReadOnlyList<SttWord>? Words, bool VendorCodeMix, TimeSpan VendorLatency);

public sealed record SttWord(string Text, int StartMs, int EndMs, double? Confidence);

/// <summary>The port of every STT vendor (FSD E12 §5.2, IR-005). Business code knows nothing else of a vendor (NFR-MAINT-001).</summary>
public interface ISpeechToText
{
    /// <summary><c>sarvam</c>, <c>azure</c>, <c>openaicompatible</c> or <c>fake</c>.</summary>
    string ProviderId { get; }

    /// <summary>The model id as configured, for the metadata row and the bake-off report.</summary>
    string ModelId { get; }

    SttCapabilities Capabilities { get; }

    /// <exception cref="SttException">The vendor failed, refused or is not configured.</exception>
    Task<SttResult> TranscribeAsync(SttRequest request, CancellationToken ct);
}

public enum SttFailure
{
    /// <summary>Timeout, 429, 5xx or no connection: worth one retry (BR-VOX-E12-06).</summary>
    Transient,

    /// <summary>The vendor refused the request (4xx) or answered with something unreadable.</summary>
    Permanent,

    /// <summary>No credentials: nothing was sent (TC-VOX-034).</summary>
    NotConfigured,
}

/// <summary>A failed vendor call. The message never holds audio, text, keys or the vendor's answer.</summary>
public sealed class SttException : Exception
{
    public SttException(SttFailure failure, string message, int? httpStatus = null)
        : base(message)
    {
        Failure = failure;
        HttpStatus = httpStatus;
    }

    public SttException()
        : this(SttFailure.Permanent, "The transcription failed.")
    {
    }

    public SttException(string message)
        : this(SttFailure.Permanent, message)
    {
    }

    public SttException(string message, Exception innerException)
        : base(message, innerException)
    {
        Failure = SttFailure.Permanent;
    }

    public SttFailure Failure { get; }

    public int? HttpStatus { get; }

    /// <summary>For the log and the metadata row: <c>http_503</c>, <c>timeout</c>, <c>not_configured</c>, ...</summary>
    public string Reason => Failure == SttFailure.NotConfigured ? "not_configured" : HttpStatus is { } status ? $"http_{status}" : Failure == SttFailure.Transient ? "unreachable" : "invalid_answer";
}
