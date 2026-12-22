using System.Collections.Frozen;
using Colorfly.Agent.Core.Conversations;
using Colorfly.Agent.Core.Results;
using Colorfly.Agent.Core.Runs.Events;

namespace Colorfly.Agent.Core.Answers;

/// <summary>
/// Every figure a text about a result may contain (E05 §3.3 step 3): cells, totals, averages, smallest and largest values,
/// the row count, the number of different names in a column, shares of the column total, and differences and changes between periods. Signs are dropped: a text says
/// "fell by 5%".
/// </summary>
public sealed class ResultNumbers
{
    // All pairs of periods up to this many rows; behind it only neighbours, which is what a text compares.
    private const int MaxRowsForAllPairs = 120;

    private readonly decimal[] whole;
    private readonly decimal[] parts;
    private readonly decimal[] percents;
    private readonly FrozenSet<string> names;

    private ResultNumbers(HashSet<decimal> whole, HashSet<decimal> parts, HashSet<decimal> percents, HashSet<string> names, HashSet<string> withDigits)
    {
        this.whole = [.. whole.Order()];
        this.parts = [.. parts.Order()];
        this.percents = [.. percents.Order()];
        this.names = names.ToFrozenSet(StringComparer.Ordinal);
        NamesWithDigits = [.. withDigits];
    }

    /// <summary>Names of the result with letters and digits, such as <c>A06 5G (4/64GB)</c>: their digits are no figures.</summary>
    internal IReadOnlyList<string> NamesWithDigits { get; }

    /// <summary>Reads all rows of a stored result.</summary>
    public static async Task<ResultNumbers> ReadAsync(ResultReader result, QuerySpec spec, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(spec);
        var (columns, names) = (result.Columns, new HashSet<string>(StringComparer.Ordinal));
        var withDigits = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var values = new List<decimal?>[columns.Count];
        for (var i = 0; i < values.Length; i++)
        {
            values[i] = [];
        }

        var different = columns.Select(column => IsFigure(column) || column.Pii ? null : new HashSet<object>()).ToList();
        var rows = 0;
        await foreach (var row in result.Rows.WithCancellation(ct))
        {
            rows++;
            for (var i = 0; i < columns.Count; i++)
            {
                if (columns[i].Pii)
                {
                    continue;
                }

                if (IsFigure(columns[i]))
                {
                    values[i].Add(row[i] switch { long number => number, decimal number => number, _ => null });
                }
                else if (row[i] is { } value)
                {
                    different[i]!.Add(value);
                    if (value is string name)
                    {
                        names.UnionWith(NumberTokens.PhrasesIn(name));
                        if (name.Any(char.IsLetter) && name.Any(char.IsDigit))
                        {
                            withDigits.Add(NumberTokens.Normalize(name).Trim());
                        }
                    }
                }
            }
        }

        HashSet<decimal> whole = [rows, result.TotalRows, .. different.OfType<HashSet<object>>().Select(set => (decimal)set.Count)], parts = [], percents = [];
        var overTime = spec.TimeGrain != TimeGrain.None || columns.Any(c => c.Type is ColumnType.Date or ColumnType.Month);
        for (var i = 0; i < columns.Count; i++)
        {
            if (IsFigure(columns[i]) && !columns[i].Pii)
            {
                AddColumn(columns[i], values[i], overTime, whole, parts, percents);
            }
        }

        return new(whole, parts, percents, names, withDigits);
    }

    internal bool Contains(NumberToken token)
    {
        if (names.Contains(token.Phrase))
        {
            return true; // part of a name, such as iPhone 17
        }

        // Half of the last digit shown, on both sides. With a rupee sign the rule is rounding, which takes the upper end up.
        var (low, high) = token.Value == decimal.MaxValue
            ? (token.Value, token.Value)
            : (token.Value - (token.Unit / 2), token.Value + (token.Unit / 2));
        var closed = !token.IsMoney && token.Scale > 1;
        if (token.IsPercent)
        {
            return HasBetween(percents, low, high, closed);
        }

        return HasBetween(parts, low, high, closed)
            || (token.Scale > 1 ? HasBetween(whole, low, high, closed) : Array.BinarySearch(whole, token.Value) >= 0);
    }

    private static bool IsFigure(ResultColumn column) => column.Type is ColumnType.WholeNumber or ColumnType.DecimalNumber;

    private static void AddColumn(
        ResultColumn column, List<decimal?> cells, bool overTime, HashSet<decimal> whole, HashSet<decimal> parts, HashSet<decimal> percents)
    {
        var exact = column.Type == ColumnType.WholeNumber ? whole : parts;
        var isPercent = column.Unit == "%";
        var figures = cells.OfType<decimal>().ToList();
        if (figures.Count == 0)
        {
            return;
        }

        foreach (var figure in figures)
        {
            Add(exact, figure);
        }

        try
        {
            var sum = figures.Sum();
            Add(exact, sum);
            Add(parts, sum / figures.Count);
            if (sum != 0)
            {
                foreach (var figure in figures)
                {
                    percents.Add(Math.Abs(figure / sum * 100));
                }
            }
        }
        catch (OverflowException)
        {
            // Then a text cannot state a total either.
        }

        if (overTime)
        {
            for (var later = 1; later < cells.Count; later++)
            {
                for (var earlier = cells.Count <= MaxRowsForAllPairs ? 0 : later - 1; earlier < later; earlier++)
                {
                    AddChange(cells[earlier], cells[later]);
                }
            }
        }

        void Add(HashSet<decimal> set, decimal figure)
        {
            set.Add(Math.Abs(figure));
            if (isPercent)
            {
                percents.Add(Math.Abs(figure));
            }
        }

        // Both directions: the rows can be sorted either way.
        void AddChange(decimal? first, decimal? second)
        {
            if (first is not { } a || second is not { } b)
            {
                return;
            }

            try
            {
                Add(exact, b - a);
                if (a != 0)
                {
                    percents.Add(Math.Abs((b - a) / a * 100));
                }

                if (b != 0)
                {
                    percents.Add(Math.Abs((a - b) / b * 100));
                }
            }
            catch (OverflowException)
            {
                // No figure of a report is this large.
            }
        }
    }

    private static bool HasBetween(decimal[] sorted, decimal low, decimal high, bool closed)
    {
        var index = Array.BinarySearch(sorted, low);
        index = index < 0 ? ~index : index;
        return index < sorted.Length && (sorted[index] < high || (closed && sorted[index] == high));
    }
}
