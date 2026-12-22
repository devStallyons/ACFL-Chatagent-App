using Colorfly.Agent.Core.Results;
using Colorfly.Agent.Core.Runs.Events;

namespace Colorfly.Agent.Infrastructure.Results;

/// <summary>
/// Calculates the aggregates of a result while it is stored (E04 §3.5). A column with personal data only gets counts: the
/// model sees the aggregates, and the smallest phone number is a phone number.
/// </summary>
internal sealed class ResultAggregator(IReadOnlyList<ResultColumn> columns)
{
    private const int MaxDistinct = 1_000;

    private readonly Column[] states = [.. columns.Select(c => new Column(c))];

    public void Add(object?[] row)
    {
        for (var i = 0; i < states.Length; i++)
        {
            states[i].Add(row[i]);
        }
    }

    public Dictionary<string, ColumnAggregates> Result()
    {
        var result = new Dictionary<string, ColumnAggregates>(StringComparer.Ordinal);
        for (var i = 0; i < states.Length; i++)
        {
            result.Add(columns[i].Name, states[i].Result());
        }

        return result;
    }

    private sealed class Column(ResultColumn column)
    {
        private readonly bool isNumber = !column.Pii && column.Type is ColumnType.WholeNumber or ColumnType.DecimalNumber;
        // As the database compares names: "Case", "CASE" and "Case " are one name.
        private readonly HashSet<string>? distinct = column.Type == ColumnType.Text ? new(StringComparer.OrdinalIgnoreCase) : null;
        private int count;
        private int nulls;
        private int zeros;
        private decimal? sum = 0;
        private decimal min = decimal.MaxValue;
        private decimal max = decimal.MinValue;

        public void Add(object? value)
        {
            if (value is null)
            {
                nulls++;
                return;
            }

            count++;
            if (distinct is { Count: < MaxDistinct })
            {
                distinct.Add(((string)value).TrimEnd());
            }

            if (isNumber)
            {
                var number = value is long whole ? whole : (decimal)value;
                zeros += number == 0 ? 1 : 0;
                min = Math.Min(min, number);
                max = Math.Max(max, number);
                try
                {
                    sum += number;
                }
                catch (OverflowException)
                {
                    sum = null; // and it stays null
                }
            }
        }

        public ColumnAggregates Result() => isNumber && count > 0
            ? new(count, nulls) { Sum = sum, Min = min, Max = max, Avg = sum / count, Zeros = zeros > 0 ? zeros : null }
            : new(count, nulls) { Distinct = distinct?.Count };
    }
}
