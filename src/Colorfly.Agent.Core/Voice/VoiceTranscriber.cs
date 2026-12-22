using System.Text;
using Colorfly.Agent.Core.Runs;

namespace Colorfly.Agent.Core.Voice;

/// <summary>Why a clip was refused: the <c>reason</c> of the field <c>audio</c> (FSD E12 §3.1 E2, §5.1).</summary>
public static class AudioProblems
{
    public const string Missing = "missing";
    public const string UnsupportedFormat = "unsupported_format";
    public const string TooLarge = "too_large";
    public const string TooLong = "too_long";
    public const string TooShort = "too_short";
}

/// <summary>A clip as the endpoint read it. Nothing of it is kept.</summary>
/// <param name="Audio">The bytes, in memory; empty with a <paramref name="Problem"/>.</param>
/// <param name="SizeBytes">Bytes received, as far as they were read.</param>
/// <param name="LanguageMode">One of <see cref="LanguageModes"/>.</param>
/// <param name="ThreadId">For the audit trail only.</param>
/// <param name="Problem">What the endpoint already found: <see cref="AudioProblems.Missing"/> or <see cref="AudioProblems.TooLarge"/>.</param>
public sealed record VoiceUpload(ReadOnlyMemory<byte> Audio, long SizeBytes, string LanguageMode, string? ThreadId, string? Problem = null);

public enum VoiceStatus
{
    /// <summary>A transcript, possibly empty (silence).</summary>
    Transcribed,

    /// <summary>The clip broke a rule of BR-VOX-E12-01: 400 VALIDATION_FAILED.</summary>
    Rejected,

    /// <summary>The vendor failed after its retry, timed out, the breaker is open or it is not configured: 503 STT_UNAVAILABLE.</summary>
    Unavailable,
}

/// <param name="Status">What happened.</param>
/// <param name="TranscriptionId">Id of the metadata row; the app may send it with the run (BR-VOX-E12-08).</param>
/// <param name="AuditId">The audit event of the transcription, when it was written.</param>
public sealed record VoiceOutcome(VoiceStatus Status, Guid TranscriptionId, string? AuditId)
{
    public string Text { get; init; } = "";

    /// <summary><c>en-IN</c>, <c>hi-IN</c> or null.</summary>
    public string? Language { get; init; }

    public bool CodeMix { get; init; }

    public double? Confidence { get; init; }

    public bool LowConfidence { get; init; }

    public int DurationMs { get; init; }

    public IReadOnlyList<SttWord>? Words { get; init; }

    /// <summary>For an empty transcript: a text the app can show.</summary>
    public string? Message { get; init; }

    /// <summary>For <see cref="VoiceStatus.Rejected"/>: one of <see cref="AudioProblems"/>.</summary>
    public string? Problem { get; init; }
}

/// <summary>Transcribes a clip and starts nothing (UC-VOX-01, FR-VOX-005).</summary>
public interface IVoiceTranscriber
{
    /// <summary>Whether the tenant of the caller may use voice: the global switch and <c>settings_json.voiceEnabled</c>.</summary>
    bool IsEnabled(TenantUserContext caller);

    /// <summary>Validates, transcribes and records the metadata row and the audit event; never stores audio or text.</summary>
    Task<VoiceOutcome> TranscribeAsync(TenantUserContext caller, VoiceUpload upload, CancellationToken ct);
}

/// <summary>What the service does with a vendor's text (UC-VOX-01 step 9, BR-VOX-E12-04, NFR-LOC-001).</summary>
public static class VoiceText
{
    /// <summary>The cap of a question (FR-API-017), in code points.</summary>
    public const int MaxLength = 2_000;

    /// <summary>NFC, trimmed, whitespace collapsed, at most 2,000 code points.</summary>
    public static string Clean(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return "";
        }

        var collapsed = new StringBuilder(text.Length);
        var space = false;
        foreach (var c in text.Normalize(NormalizationForm.FormC))
        {
            if (char.IsWhiteSpace(c) || char.IsControl(c))
            {
                space = collapsed.Length > 0;
                continue;
            }

            if (space)
            {
                collapsed.Append(' ');
                space = false;
            }

            collapsed.Append(c);
        }

        var result = collapsed.ToString();
        var runes = 0;
        for (var i = 0; i < result.Length; i += char.IsSurrogatePair(result, i) ? 2 : 1)
        {
            if (++runes > MaxLength)
            {
                return result[..i].TrimEnd();
            }
        }

        return result;
    }

    /// <summary>True when the text has Devanagari and at least 2 Latin-script words, or the vendor says so.</summary>
    public static bool IsCodeMix(string text, bool vendorCodeMix)
    {
        if (vendorCodeMix)
        {
            return true;
        }

        ArgumentNullException.ThrowIfNull(text);
        var devanagari = text.Any(c => c is >= 'ऀ' and <= 'ॿ');
        var latinWords = text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Count(word => word.Any(char.IsAsciiLetter));
        return devanagari && latinWords >= 2;
    }
}
