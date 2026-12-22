using System.Globalization;
using System.Text.RegularExpressions;

namespace Colorfly.Agent.Infrastructure.Queries;

/// <summary>A header from the name of a column in generated SQL: <c>net_value</c> becomes "Net Value" (BR-ANS-E08-35).</summary>
internal static partial class ColumnTitle
{
    /// <summary>Words that people write in capitals.</summary>
    private static readonly HashSet<string> Capitals = new(StringComparer.OrdinalIgnoreCase)
    {
        "sh", "bm", "zm", "zsm", "asm", "abm", "so", "tse", "mdd", "smd", "sku", "mop", "mrp", "wod", "mtd", "lmtd", "lymtd", "ytd", "lytd", "ftd",
    };

    /// <summary>A name that is written for readers, with spaces, capitals or other letters, stays as it is.</summary>
    public static string Of(string name) => !PlainName().IsMatch(name) ? name
        : string.Join(' ', name.Split('_', StringSplitOptions.RemoveEmptyEntries).Select(word =>
            word == "pct" ? "%" : Capitals.Contains(word) ? word.ToUpperInvariant() : char.ToUpper(word[0], CultureInfo.InvariantCulture) + word[1..]));

    [GeneratedRegex("^[a-z0-9]+(_[a-z0-9]+)*$", RegexOptions.CultureInvariant)]
    private static partial Regex PlainName();
}
