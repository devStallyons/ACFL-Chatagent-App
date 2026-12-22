using System.Globalization;
using System.Text;

namespace Colorfly.Agent.Core.Voice;

/// <summary>
/// Scoring of the STT bake-off (BR-VOX-E12-09): the same normalisation of reference and hypothesis, word error rate and
/// entity-token error rate.
/// </summary>
public static class TranscriptScoring
{
    private static readonly Dictionary<string, long> Units = new(StringComparer.Ordinal)
    {
        // English
        ["zero"] = 0, ["one"] = 1, ["two"] = 2, ["three"] = 3, ["four"] = 4, ["five"] = 5, ["six"] = 6, ["seven"] = 7, ["eight"] = 8,
        ["nine"] = 9, ["ten"] = 10, ["eleven"] = 11, ["twelve"] = 12, ["thirteen"] = 13, ["fourteen"] = 14, ["fifteen"] = 15,
        ["sixteen"] = 16, ["seventeen"] = 17, ["eighteen"] = 18, ["nineteen"] = 19, ["twenty"] = 20, ["thirty"] = 30, ["forty"] = 40,
        ["fifty"] = 50, ["sixty"] = 60, ["seventy"] = 70, ["eighty"] = 80, ["ninety"] = 90,

        // Hindi, romanised as speakers write it
        ["ek"] = 1, ["do"] = 2, ["teen"] = 3, ["char"] = 4, ["chaar"] = 4, ["paanch"] = 5, ["panch"] = 5, ["chhe"] = 6, ["chhah"] = 6,
        ["saat"] = 7, ["aath"] = 8, ["nau"] = 9, ["das"] = 10, ["bees"] = 20, ["tees"] = 30, ["chalis"] = 40, ["chaalis"] = 40,
        ["pachas"] = 50, ["pachaas"] = 50, ["saath"] = 60, ["sattar"] = 70, ["assi"] = 80, ["nabbe"] = 90,
    };

    private static readonly Dictionary<string, long> Scales = new(StringComparer.Ordinal)
    {
        ["thousand"] = 1_000, ["hazar"] = 1_000, ["hazaar"] = 1_000, ["million"] = 1_000_000, ["lakh"] = 100_000, ["lac"] = 100_000,
        ["crore"] = 10_000_000, ["karod"] = 10_000_000, ["karor"] = 10_000_000,
    };

    private static readonly HashSet<string> Hundreds = new(StringComparer.Ordinal) { "hundred", "sau" };

    /// <summary>NFC, lower-case Latin, no punctuation, one space between words, number words as digits.</summary>
    public static IReadOnlyList<string> Normalise(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return [];
        }

        var plain = new StringBuilder(text.Length);
        foreach (var c in text.Normalize(NormalizationForm.FormC))
        {
            var category = CharUnicodeInfo.GetUnicodeCategory(c);
            if (c is >= '०' and <= '९')
            {
                plain.Append((char)('0' + (c - '०'))); // Devanagari digits
            }
            else if (char.IsLetterOrDigit(c) || category is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark)
            {
                plain.Append(char.IsAsciiLetter(c) ? char.ToLowerInvariant(c) : c);
            }
            else
            {
                plain.Append(' ');
            }
        }

        var words = plain.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var result = new List<string>(words.Length);
        for (var i = 0; i < words.Length;)
        {
            if (TryReadNumber(words, ref i, out var number))
            {
                result.Add(number.ToString(CultureInfo.InvariantCulture));
            }
            else
            {
                result.Add(words[i++]);
            }
        }

        return result;
    }

    /// <summary>(S + D + I) / N over the words of the reference; 0 for an empty reference with an empty hypothesis.</summary>
    public static double WordErrorRate(string? reference, string? hypothesis)
    {
        var expected = Normalise(reference);
        var actual = Normalise(hypothesis);
        if (expected.Count == 0)
        {
            return actual.Count == 0 ? 0 : 1;
        }

        return (double)EditDistance(expected, actual) / expected.Count;
    }

    /// <summary>Share of the entity tokens of the reference that do not appear exactly in the hypothesis; null without entities.</summary>
    public static double? EntityTokenErrorRate(IReadOnlyList<string> entities, string? hypothesis)
    {
        ArgumentNullException.ThrowIfNull(entities);
        var expected = entities.Select(Normalise).Where(entity => entity.Count > 0).ToList();
        if (expected.Count == 0)
        {
            return null;
        }

        var actual = Normalise(hypothesis);
        return (double)expected.Count(entity => !Contains(actual, entity)) / expected.Count;
    }

    /// <summary>How many entities missed, for sums over a set.</summary>
    public static (int Missed, int Total) EntityMisses(IReadOnlyList<string> entities, string? hypothesis)
    {
        ArgumentNullException.ThrowIfNull(entities);
        var expected = entities.Select(Normalise).Where(entity => entity.Count > 0).ToList();
        var actual = Normalise(hypothesis);
        return (expected.Count(entity => !Contains(actual, entity)), expected.Count);
    }

    /// <summary>Word edits between two normalised texts.</summary>
    public static int EditDistance(IReadOnlyList<string> expected, IReadOnlyList<string> actual)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(actual);
        var previous = new int[actual.Count + 1];
        var current = new int[actual.Count + 1];
        for (var j = 0; j <= actual.Count; j++)
        {
            previous[j] = j;
        }

        for (var i = 1; i <= expected.Count; i++)
        {
            current[0] = i;
            for (var j = 1; j <= actual.Count; j++)
            {
                var substitution = previous[j - 1] + (string.Equals(expected[i - 1], actual[j - 1], StringComparison.Ordinal) ? 0 : 1);
                current[j] = Math.Min(substitution, Math.Min(previous[j] + 1, current[j - 1] + 1));
            }

            (previous, current) = (current, previous);
        }

        return previous[actual.Count];
    }

    private static bool Contains(IReadOnlyList<string> words, IReadOnlyList<string> entity)
    {
        for (var start = 0; start + entity.Count <= words.Count; start++)
        {
            var match = true;
            for (var k = 0; k < entity.Count && match; k++)
            {
                match = string.Equals(words[start + k], entity[k], StringComparison.Ordinal);
            }

            if (match)
            {
                return true;
            }
        }

        return false;
    }

    // A run of number words and digits, such as "pachaas hazaar" or "2 lakh", as one number.
    private static bool TryReadNumber(string[] words, ref int index, out long number)
    {
        long total = 0, current = 0;
        var any = false;
        for (; index < words.Length; index++)
        {
            var word = words[index];
            if (Units.TryGetValue(word, out var unit))
            {
                current += unit;
            }
            else if (word.All(char.IsAsciiDigit) && word.Length <= 12 && (any || index + 1 >= words.Length || IsNumberWord(words[index + 1])))
            {
                current += long.Parse(word, CultureInfo.InvariantCulture);
            }
            else if (any && Hundreds.Contains(word))
            {
                current = (current == 0 ? 1 : current) * 100;
            }
            else if (any && Scales.TryGetValue(word, out var scale))
            {
                total += (current == 0 ? 1 : current) * scale;
                current = 0;
            }
            else
            {
                break;
            }

            any = true;
        }

        number = total + current;
        return any; // without a number word the index has not moved
    }

    private static bool IsNumberWord(string word) => Units.ContainsKey(word) || Scales.ContainsKey(word) || Hundreds.Contains(word);
}
