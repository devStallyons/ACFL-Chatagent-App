using System.Text.RegularExpressions;
using Colorfly.Agent.Core.Text;

namespace Colorfly.Agent.Core.Answers;

/// <summary>The text of the model as every client can show it: no Markdown, and not longer than a phone screen (BR-ANS-E08-07).</summary>
internal static partial class PlainText
{
    private const string SentenceEnds = ".!?।\n";

    public static string Of(string text, int maxLength)
    {
        var plain = Headings().Replace(Bullets().Replace(SafeText.Normalize(text), "• "), "");
        plain = plain.Replace("**", "", StringComparison.Ordinal).Replace("__", "", StringComparison.Ordinal).Replace("`", "", StringComparison.Ordinal).Trim();
        if (plain.Length <= maxLength)
        {
            return plain;
        }

        // Behind the last whole sentence. A point inside a figure is no end.
        for (var i = maxLength - 1; i > 0; i--)
        {
            if (SentenceEnds.Contains(plain[i], StringComparison.Ordinal) && char.IsWhiteSpace(plain[i + 1]))
            {
                return plain[..(i + 1)].TrimEnd();
            }
        }

        // Without one, between words: the number check has seen the whole text, so a figure must not lose its end.
        var end = SafeText.LengthWithin(plain, 0, maxLength - 1);
        while (end > 0 && !char.IsWhiteSpace(plain[end]))
        {
            end--;
        }

        return end > 0 ? plain[..end].TrimEnd() + "…" : SafeText.Cut(plain, maxLength);
    }

    [GeneratedRegex(@"^[ \t]*[-*][ \t]+", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex Bullets();

    [GeneratedRegex(@"^#{1,6}[ \t]+", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex Headings();
}
