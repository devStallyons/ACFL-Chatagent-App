using System.Text;
using Colorfly.Agent.Core.Text;

namespace Colorfly.Agent.Core.Exports;

/// <summary>Makes a text harmless for a file that Excel opens.</summary>
public static class ExportText
{
    /// <summary>Excel takes 32,767.</summary>
    private const int MaxLength = 32_000;

    /// <summary>
    /// NFC, without characters that XML does not have, at most 32,000 characters (BR-EXP-E09-07, 13). A text that a
    /// spreadsheet would run as a formula gets an apostrophe in front (BR-EXP-E09-03).
    /// </summary>
    public static string Clean(string text)
    {
        // Cut before the apostrophe goes in front, so that the limit holds for what is written.
        var clean = Normalized(text);
        var risky = clean is ['=' or '+' or '-' or '@' or '\t' or '\r', ..];
        clean = SafeText.Cut(clean, risky ? MaxLength - 1 : MaxLength);
        return risky ? "'" + clean : clean;
    }

    /// <summary>NFC and without characters that XML does not have, for a text of a document that no spreadsheet reads.</summary>
    public static string Plain(string text) => SafeText.Cut(Normalized(text), MaxLength);

    private static string Normalized(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var kept = new StringBuilder(text.Length);
        foreach (var rune in text.EnumerateRunes()) // half of a surrogate pair becomes U+FFFD
        {
            if (rune.Value is '\t' or '\n' or '\r' || (rune.Value is >= 0x20 and not (0xFFFE or 0xFFFF)))
            {
                kept.Append(rune.ToString());
            }
        }

        return SafeText.Normalize(kept.ToString());
    }
}
