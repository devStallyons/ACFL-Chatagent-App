using System.Text;
using Colorfly.Agent.Core.Tenancy;

namespace Colorfly.Agent.Core.Language;

/// <summary>Language of the answer (DR-0091).</summary>
public enum ReplyLanguage
{
    English,

    /// <summary>Hindi in Devanagari.</summary>
    Hindi,

    /// <summary>Hindi in Latin letters, mixed with English.</summary>
    Hinglish,
}

public static class ReplyLanguages
{
    /// <summary><c>en</c>, <c>hi</c> or <c>hi-Latn</c>.</summary>
    public static string TagOf(ReplyLanguage language) => language switch
    {
        ReplyLanguage.English => "en",
        ReplyLanguage.Hindi => "hi",
        ReplyLanguage.Hinglish => "hi-Latn",
        _ => throw new ArgumentOutOfRangeException(nameof(language), language, null),
    };
}

/// <summary>Finds the language of a question (BR-AGT-E05-11).</summary>
public static class LanguageDetector
{
    private const double DevanagariShare = 0.30;
    private const int HinglishHits = 2;

    /// <summary>
    /// The language of a tapped choice. Its label is a name as the data writes it, such as "ZSM-1" or "Last month", and
    /// says nothing about the language of the user: the answer keeps that of the question it answers. A label in Hindi or
    /// Hinglish counts as it is.
    /// </summary>
    /// <param name="label">Text of the tapped choice.</param>
    /// <param name="earlier">The question the user asked before, then the question back; the first one with text counts.</param>
    /// <param name="settings">The tenant can force English.</param>
    /// <param name="hinglishWords">Lexicon in lower case.</param>
    public static ReplyLanguage DetectChoice(string label, IEnumerable<string?> earlier, TenantSettings settings, IReadOnlySet<string> hinglishWords)
    {
        ArgumentNullException.ThrowIfNull(earlier);
        var own = Detect(label, settings, hinglishWords);
        if (own != ReplyLanguage.English || settings.Language.Reply == "en")
        {
            return own;
        }

        return earlier.FirstOrDefault(text => !string.IsNullOrWhiteSpace(text)) is { } question ? Detect(question, settings, hinglishWords) : own;
    }

    /// <param name="text">The question.</param>
    /// <param name="settings">The tenant can force English.</param>
    /// <param name="hinglishWords">Lexicon in lower case.</param>
    public static ReplyLanguage Detect(string text, TenantSettings settings, IReadOnlySet<string> hinglishWords)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(hinglishWords);
        if (settings.Language.Reply == "en")
        {
            return ReplyLanguage.English;
        }

        int letters = 0, devanagari = 0, hits = 0;
        var word = new StringBuilder();
        foreach (var rune in text.EnumerateRunes())
        {
            // The vowel signs of Devanagari are marks, not letters; they count with it.
            var isDevanagari = rune.Value is >= 0x0900 and <= 0x097F && !Rune.IsDigit(rune) && !Rune.IsPunctuation(rune);
            if (isDevanagari || Rune.IsLetter(rune))
            {
                letters++;
                devanagari += isDevanagari ? 1 : 0;
                word.Append(Rune.ToLowerInvariant(rune).ToString());
                continue;
            }

            EndWord();
        }

        EndWord();
        if (letters > 0 && devanagari >= DevanagariShare * letters)
        {
            return ReplyLanguage.Hindi;
        }

        return hits >= HinglishHits ? ReplyLanguage.Hinglish : ReplyLanguage.English;

        void EndWord()
        {
            if (word.Length > 0 && hinglishWords.Contains(word.ToString()))
            {
                hits++;
            }

            word.Clear();
        }
    }
}
