using System.Text.RegularExpressions;
using Colorfly.Agent.Core.Text;

namespace Colorfly.Agent.Core.Results;

/// <summary>Handle of a stored result: <c>rs_</c> and 130 random bits (BR-CONV-E04-14). It says nothing about its owner.</summary>
public static partial class ResultHandle
{
    public static string New() => "rs_" + Crockford32.Random(26);

    public static bool IsValid(ReadOnlySpan<char> value) => Pattern().IsMatch(value);

    [GeneratedRegex(@"^rs_[0-9A-HJKMNP-TV-Z]{26}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Pattern();
}
