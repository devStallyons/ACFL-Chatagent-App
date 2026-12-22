using System.Globalization;
using System.Text.RegularExpressions;

namespace Colorfly.Agent.Core.Privacy;

/// <summary>The tokens the model sees instead of personal data: <c>[[PII:&lt;kind&gt;:&lt;n&gt;]]</c> (BR-SEC-E15-06).</summary>
public static partial class PiiTokens
{
    /// <summary>What a token stands for in a text that is checked for figures: a token has no figure of a result.</summary>
    public const string Placeholder = "[[PII]]";

    public static string Format(PiiKind kind, int number) =>
        string.Create(CultureInfo.InvariantCulture, $"[[PII:{PiiKinds.NameOf(kind)}:{number}]]");

    /// <summary>True when the whole value is one token, with spaces around it or not.</summary>
    public static bool IsToken(string? value) => value is not null && Whole().IsMatch(value);

    /// <summary>True when the text holds at least one token, or something that looks like one.</summary>
    public static bool HasAny(string? text) => text is not null && text.Contains("[[PII", StringComparison.OrdinalIgnoreCase);

    /// <summary>The tokens of a text, in order, each once.</summary>
    public static IReadOnlyList<string> Find(string text) =>
        [.. Token().Matches(text).Select(match => match.Value).Distinct(StringComparer.Ordinal)];

    /// <summary>Replaces each token, and each broken one, with what the function gives for it (null: the token itself).</summary>
    public static string Replace(string text, Func<string, string> replacement)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(replacement);
        return HasAny(text) ? Loose().Replace(text, match => replacement(match.Value)) : text;
    }

    /// <summary>The text without the digits of its tokens, for the number check.</summary>
    public static string Blank(string text) => Replace(text, _ => Placeholder);

    /// <summary>A token in its normal form; null for a text that is not one.</summary>
    public static string? Normalise(string value) => Whole().Match(value) is { Success: true } match ? match.Groups["t"].Value : null;

    [GeneratedRegex(@"\[\[PII:(?:name|phone|email|address|govId|other):[1-9][0-9]{0,8}\]\]", RegexOptions.CultureInvariant)]
    private static partial Regex Token();

    [GeneratedRegex(@"\A\s*(?<t>\[\[PII:(?:name|phone|email|address|govId|other):[1-9][0-9]{0,8}\]\])\s*\z", RegexOptions.CultureInvariant)]
    private static partial Regex Whole();

    // Also forms the model has changed (case, spaces, an unknown kind): they are never shown as they are.
    [GeneratedRegex(@"\[\[\s*PII\s*:[^\]\r\n]{0,40}\]\]", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex Loose();
}
