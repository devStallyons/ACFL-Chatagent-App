using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Colorfly.Agent.Core.Answers;

/// <summary>A number as it stands in a text.</summary>
/// <param name="Text">For the feedback to the model.</param>
/// <param name="Value">Without sign and scaled: 12.4 lakh is 1,240,000.</param>
/// <param name="Scale">1, or 1,000, 100,000, 10,000,000 and so on for a word such as lakh.</param>
/// <param name="Unit">Value of the last digit shown: 10,000 for 12.4 lakh.</param>
/// <param name="IsPercent">Followed by a percent sign.</param>
/// <param name="IsMoney">With a rupee sign.</param>
/// <param name="IsGrouped">Written with separators.</param>
/// <param name="Phrase">The word before it and the number, in lower case, for example <c>iphone 17</c>.</param>
internal sealed record NumberToken(
    string Text, decimal Value, decimal Scale, decimal Unit, bool IsPercent, bool IsMoney, bool IsGrouped, string Phrase)
{
    public bool IsPlainInteger => Scale == 1 && Unit == 1 && !IsPercent && !IsMoney;

    /// <summary>Followed by a word for days, as in "27 दिन".</summary>
    public bool IsDays { get; init; }

    /// <summary>With commas that are neither Indian (1,23,456) nor international (1,234,567) grouping, such as 1,00.66.</summary>
    public bool IsMisgrouped { get; init; }
}

/// <summary>Finds the numbers of a text and leaves out those that are no figures: dates, years, financial years, model names.</summary>
internal static partial class NumberTokens
{
    private const string EnglishMonth = "jan(?:uary)?|feb(?:ruary)?|mar(?:ch)?|apr(?:il)?|may|june?|july?|aug(?:ust)?|sep(?:t|tember)?|oct(?:ober)?|nov(?:ember)?|dec(?:ember)?";
    private const string HindiMonth = "जनवरी|फरवरी|फ़रवरी|मार्च|अप्रैल|मई|जून|जुलाई|अगस्त|सितंबर|सितम्बर|अक्टूबर|अक्तूबर|नवंबर|नवम्बर|दिसंबर|दिसम्बर";
    private const string Month = "(?:" + EnglishMonth + "|" + HindiMonth + @")(?![\p{L}\p{M}])";
    private const string Day = @"(?:0?[1-9]|[12]\d|3[01])(?:st|nd|rd|th)?(?!\d)";
    private const string Year = @"(?:19[9]\d|20\d\d|2100)";
    private const string Start = @"(?<![\p{L}\p{N}])";
    private const string DayTo = @"(?:-|–|to|से)\s*";
    private const string DayWord = "तारीख|तारीख़|tarikh|tareekh|tarik";

    private static readonly (string Word, decimal Scale)[] Scales =
    [
        ("k", 1_000m), ("thousand", 1_000m), ("हज़ार", 1_000m), ("हजार", 1_000m), ("hazar", 1_000m), ("hazaar", 1_000m),
        ("l", 100_000m), ("lakh", 100_000m), ("lakhs", 100_000m), ("lac", 100_000m), ("lacs", 100_000m), ("लाख", 100_000m),
        ("mn", 1_000_000m), ("million", 1_000_000m),
        ("cr", 10_000_000m), ("crore", 10_000_000m), ("crores", 10_000_000m), ("करोड़", 10_000_000m), ("करोड", 10_000_000m),
        ("bn", 1_000_000_000m), ("billion", 1_000_000_000m),
    ];

    // NFC keeps some Devanagari letters in two parts, so the words are normalised like the text.
    private static readonly Dictionary<string, decimal> ScaleOf =
        Scales.Select(s => (Word: s.Word.Normalize(NormalizationForm.FormC), s.Scale)).DistinctBy(s => s.Word).ToDictionary(s => s.Word, s => s.Scale, StringComparer.Ordinal);

    /// <summary>NFC, ASCII digits, and no invisible characters that could hide a number.</summary>
    public static string Normalize(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var result = new StringBuilder(text.Length);
        foreach (var c in text.Normalize(NormalizationForm.FormC))
        {
            if (char.GetUnicodeCategory(c) == UnicodeCategory.DecimalDigitNumber)
            {
                result.Append((char)('0' + (int)char.GetNumericValue(c)));
            }
            else if (char.GetUnicodeCategory(c) != UnicodeCategory.Format)
            {
                result.Append(c is ' ' or ' ' or ' ' ? ' ' : c);
            }
        }

        return result.ToString();
    }

    public static IReadOnlyList<NumberToken> Find(string text)
    {
        // Blanks of the same length keep the words around a date apart.
        var rest = Dates().Replace(Normalize(text), match => new string('\n', match.Length));
        rest = Sizes().Replace(rest, match => new string('\n', match.Length));
        var tokens = new List<NumberToken>();
        foreach (Match match in Numbers().Matches(rest))
        {
            var word = match.Groups["word"].Value.ToLowerInvariant();
            var scale = 1m;
            var isPercent = match.Groups["percent"].Success;
            if (word.Length > 0 && !ScaleOf.TryGetValue(word, out scale))
            {
                if (match.Groups["space"].Length == 0 && Suffixes().IsMatch(word))
                {
                    continue; // 5G, 128GB, 2nd
                }

                scale = 1m;
            }

            var digits = match.Groups["number"].Value;
            var grouped = digits.Contains(',', StringComparison.Ordinal);
            if (!decimal.TryParse(digits.Replace(",", "", StringComparison.Ordinal), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value))
            {
                // Too long for any figure of a report: no result can contain it.
                tokens.Add(new(match.Groups["shown"].Value, decimal.MaxValue, 1, 1, isPercent, IsMoney: false, grouped, ""));
                continue;
            }

            var dot = digits.IndexOf('.', StringComparison.Ordinal);
            var unit = scale;
            for (var i = dot < 0 ? digits.Length : dot + 1; i < digits.Length; i++)
            {
                unit /= 10;
            }

            var shown = match.Groups["shown"].Value + (scale == 1m && !isPercent ? "" : match.Groups["behind"].Value);
            tokens.Add(new(
                shown, value * scale, scale, unit, isPercent, match.Groups["money"].Success, grouped,
                $"{match.Groups["before"].Value.ToLowerInvariant()} {digits}".Trim())
            {
                IsDays = DayWords.Contains(word),
                IsMisgrouped = grouped && !Groups().IsMatch(dot < 0 ? digits : digits[..dot]),
            });
        }

        return tokens;
    }

    /// <summary>
    /// How many days the periods of a text have, such as 27 for "1 से 27 अक्टूबर" or "01-Oct-2026 से 27-Oct-2026". A rate
    /// per day names them ("27 दिनों में"), and they are no figure of a result.
    /// </summary>
    public static IReadOnlySet<decimal> DayCountsOf(string text)
    {
        var counts = new HashSet<decimal>();
        var plain = Normalize(text);
        foreach (Match match in FullDateRanges().Matches(plain))
        {
            if (DateOnly.TryParseExact(match.Groups["from"].Value, "dd-MMM-yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var from)
                && DateOnly.TryParseExact(match.Groups["to"].Value, "dd-MMM-yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var to)
                && to >= from)
            {
                counts.Add(to.DayNumber - from.DayNumber + 1);
            }
        }

        foreach (Match match in DayRanges().Matches(plain))
        {
            var (from, to) = (int.Parse(match.Groups["from"].Value, CultureInfo.InvariantCulture), int.Parse(match.Groups["to"].Value, CultureInfo.InvariantCulture));
            if (to >= from)
            {
                counts.Add(to - from + 1);
            }
        }

        return counts;
    }

    /// <summary>
    /// Blanks the names in a text, longest first and only where they stand as a whole, so that the digits of a name
    /// such as <c>A06 5G (4/64GB)</c> are not read as figures. Figures before and after a name are still read.
    /// </summary>
    public static string HideNames(string text, IEnumerable<string> names)
    {
        ArgumentNullException.ThrowIfNull(names);
        var rest = Normalize(text);
        foreach (var name in names.Where(name => name.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).OrderByDescending(name => name.Length))
        {
            for (var at = rest.IndexOf(name, StringComparison.OrdinalIgnoreCase); at >= 0; at = rest.IndexOf(name, at + 1, StringComparison.OrdinalIgnoreCase))
            {
                var end = at + name.Length;
                if ((at == 0 || !char.IsLetterOrDigit(rest[at - 1])) && (end == rest.Length || !char.IsLetterOrDigit(rest[end])))
                {
                    rest = string.Concat(rest.AsSpan(0, at), new string('\n', name.Length), rest.AsSpan(end));
                }
            }
        }

        return rest;
    }

    /// <summary>Word-and-number pairs of a name, as in <see cref="NumberToken.Phrase"/>.</summary>
    public static IEnumerable<string> PhrasesIn(string name) =>
        NamePhrases().Matches(Normalize(name)).Select(match => $"{match.Groups[1].Value.ToLowerInvariant()} {match.Groups[2].Value}");

    [GeneratedRegex(
        Start + @"(?:\d{4}-\d{2}-\d{2}(?!\d)" // 2026-11-30
        + @"|\d{1,2}[/.]\d{1,2}[/.](?:\d{4}|\d{2})(?![\d/])" // 30/11/2026
        + @"|\d{1,2}-\d{1,2}-\d{4}(?!\d)" // 30-11-2026
        + @"|(?:" + Day + @"\s*(?:-|–|to|से)\s*)?" + Day + @"[\s-]*" + Month + @"(?:[\s,-]*" + Year + @"(?!\d))?" // 1-30 Nov 2026
        + "|" + Month + @"(?:[\s,.-]*" + Year + @")?\s*\(\s*" + Day + @"\s*" + DayTo + Day + @"\s*(?:" + DayWord + @")?\s*\)" // अगस्त 2026 (1-30), अक्टूबर (1 से 27)
        + "|" + Month + @"[\s,.-]*" + Day + @"\s*" + DayTo + Day + @"(?:[\s,]*" + Year + @"(?!\d))?" // Aug 1-30, 2026
        + "|" + Month + @"[\s,.-]*(?:" + Day + @"\s*,\s*)?" + Year + @"(?!\d)" // Nov 30, 2026 and Nov 2026
        + "|" + Day + @"\s*" + DayTo + Day + @"\s*(?:" + DayWord + ")" // 1 से 30 तारीख
        + "|" + Year + @"\s+(?:के|की|का)\s+" + Month // 2026 के अगस्त
        + "|" + Month + @"\s*['’]\d{2}(?!\d)" // Sep '26
        + @"|(?:fy|वित्त(?:ीय)?\s+वर्ष)\s*'?(?:\d{4}|\d{2})(?:\s*[-–/]\s*(?:\d{4}|\d{2}))?(?!\d)" // FY 2026-27
        + @"|q[1-4](?![\p{L}\p{N}]))",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Dates();

    private static readonly HashSet<string> DayWords = new(
        new[] { "दिन", "दिनों", "day", "days", "din", "dino", "dinon" }.Select(word => word.Normalize(NormalizationForm.FormC)), StringComparer.Ordinal);

    // 01-Oct-2026 से 27-Oct-2026, as the interpretation line writes a period.
    [GeneratedRegex(@"(?<from>\d{2}-[A-Za-z]{3}-\d{4})\s*(?:-|–|to|से)\s*(?<to>\d{2}-[A-Za-z]{3}-\d{4})", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FullDateRanges();

    // 1 से 27 (अक्टूबर), Oct 1-27: the days of one month.
    [GeneratedRegex(Start + @"(?<from>0?[1-9]|[12]\d|3[01])(?:st|nd|rd|th)?\s*(?:-|–|to|से)\s*(?<to>0?[1-9]|[12]\d|3[01])(?:st|nd|rd|th)?(?!\d)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DayRanges();

    // Not inside a word, such as S26 or ASM-T01.
    // The word behind the number is only looked at: it can belong to the next one.
    [GeneratedRegex(
        @"(?:(?<before>(?!(?:rs|inr)(?!\p{L}))\p{L}[\p{L}\p{M}]*)[ ])?(?<![\p{L}\p{M}][-_/]?)(?<![\p{N}.,])(?<shown>(?:(?<money>₹|rs\.?|inr)[ ]*)?[-+−]?(?<number>\d+(?:,\d+)*(?:\.\d+)?))"
        + @"(?=(?<behind>(?<space>[ \t-]{0,2})(?:(?<percent>%|percent(?:age)?(?!\p{L})|प्रतिशत(?![\p{L}\p{M}]))|(?<word>\p{L}[\p{L}\p{M}]*))))?",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Numbers();

    // The whole part of a grouped number: 1,234 and 1,23,456 (Indian) or 1,234,567 (international).
    [GeneratedRegex(@"^(?:\d{1,2}(?:,\d{2})*,\d{3}|\d{1,3}(?:,\d{3})+)$", RegexOptions.CultureInvariant)]
    private static partial Regex Groups();

    // Memory of a phone: 4/64GB, 6 / 128 GB, 8+256GB.
    [GeneratedRegex(Start + @"\d{1,2}\s*(?:gb)?\s*[/+]\s*\d{1,4}\s*(?:gb|tb)(?![\p{L}])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Sizes();

    [GeneratedRegex(@"^(?:g|gb|tb|mb|mah|mp|hz|w|mm|cm|inch|st|nd|rd|th|x)$", RegexOptions.CultureInvariant)]
    private static partial Regex Suffixes();

    [GeneratedRegex(@"(\p{L}[\p{L}\p{M}\p{N}]*) (\d+(?:\.\d+)?)(?![\p{N}])", RegexOptions.CultureInvariant)]
    private static partial Regex NamePhrases();
}
