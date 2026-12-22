using System.Text.RegularExpressions;
using Colorfly.Agent.Core.Text;

namespace Colorfly.Agent.Core.Tenancy;

/// <summary>The public, random identifier of a tenant (BR-TEN-E02-07): <c>tn_</c> and 130 random bits.</summary>
public static partial class TenantIdentifier
{
    public static string New() => "tn_" + Crockford32.Random(26);

    public static bool IsValid(ReadOnlySpan<char> value) => Pattern().IsMatch(value);

    [GeneratedRegex(@"^tn_[0-9A-HJKMNP-TV-Z]{26}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Pattern();
}
