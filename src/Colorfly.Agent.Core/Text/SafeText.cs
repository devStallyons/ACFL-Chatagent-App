using System.Globalization;
using System.Text;

namespace Colorfly.Agent.Core.Text;

/// <summary>Cuts a text only between characters as a reader sees them, so a Hindi vowel sign keeps its letter (BR-ANS-E08-38).</summary>
internal static class SafeText
{
    /// <summary>The text with at most <paramref name="max"/> UTF-16 characters, the last one a "…" when something was cut.</summary>
    public static string Cut(string text, int max) =>
        text.Length <= max ? text : text[..LengthWithin(text, 0, max - 1)].TrimEnd() + "…";

    /// <summary>The same, counted in characters as a reader sees them.</summary>
    public static string CutCharacters(string text, int max)
    {
        var starts = StringInfo.ParseCombiningCharacters(text);
        return starts.Length <= max ? text : text[..starts[max]].TrimEnd() + "…";
    }

    /// <summary>How much of the text from <paramref name="start"/> fits into <paramref name="max"/> without splitting a character. At least one.</summary>
    public static int LengthWithin(string text, int start, int max)
    {
        var length = 0;
        while (start + length < text.Length)
        {
            var next = StringInfo.GetNextTextElementLength(text, start + length);
            if (length > 0 && length + next > max)
            {
                break;
            }

            length += next;
        }

        return length;
    }

    /// <summary>One form for the same letters, whatever the source wrote (BR-ANS-E08-37).</summary>
    public static string Normalize(string text)
    {
        try
        {
            return text.Normalize(NormalizationForm.FormC);
        }
        catch (ArgumentException)
        {
            return text; // half of a surrogate pair in the database; shown as it is
        }
    }
}
