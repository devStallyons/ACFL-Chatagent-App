using System.Globalization;
using System.Numerics;
using Colorfly.Agent.Core.Results;
using Colorfly.Agent.Core.Runs.Events;
using Colorfly.Agent.Core.Text;

namespace Colorfly.Agent.Core.Answers;

/// <summary>A result column as a chart uses it.</summary>
internal sealed record ChartField(int Index, ResultColumn Column, TableColumn Shown)
{
    public string Name => Column.Name;

    public string Label => SafeText.Normalize(Column.Label);

    public bool IsFigure => !Shown.Masked && Shown.Role == ColumnRole.Measure;

    public bool IsTime => !Shown.Masked && Shown.Type is ColumnType.Date or ColumnType.Month;

    public bool CanBeAxis => !Shown.Masked && (IsTime || Shown.Type == ColumnType.Text);
}

/// <summary>The figures of a chart by category and series. It only ever copies stored values or adds them up (BR-ANS-E08-17).</summary>
/// <param name="x">Column of the categories.</param>
/// <param name="series">Column that splits the figures, or null: then every measure is a series.</param>
/// <param name="measures">1-3 measures of one unit.</param>
/// <param name="additive">Whether the values may be added up.</param>
internal sealed class ChartData(ChartField x, ChartField? series, IReadOnlyList<ChartField> measures, bool additive)
{
    private const string MonthFormat = "yyyy-MM";
    private const string DayFormat = "yyyy-MM-dd";
    private const string NoValue = "-";
    private const int MaxLabel = 24;

    /// <summary>Key of the rest; no name in a database has this character.</summary>
    private const string OtherKey = "\u001f";

    private readonly Dictionary<(string Category, string Series), decimal?> values = [];
    private string otherLabel = "";

    public ChartField X { get; } = x;

    public ChartField? Series { get; } = series;

    public IReadOnlyList<ChartField> Measures { get; } = measures;

    public bool IsAdditive { get; } = additive;

    public List<string> Categories { get; private set; } = [];

    public List<string> SeriesKeys { get; private set; } = [];

    public int Points => Categories.Count * SeriesKeys.Count;

    /// <summary>False when a category comes more than once and its figures may not be added up.</summary>
    public bool TryRead(IEnumerable<object?[]> rows)
    {
        foreach (var row in rows)
        {
            if (X.IsTime && row[X.Index] is null)
            {
                continue; // no place on a time axis
            }

            var category = KeyOf(X, row);
            foreach (var measure in Measures)
            {
                var name = Series is null ? measure.Name : KeyOf(Series, row);
                var value = TableBuilder.ValueOf(row[measure.Index], measure.Column, measure.Shown) switch
                {
                    decimal number => number,
                    long number => (decimal?)number,
                    _ => null,
                };
                if (!values.TryAdd((category, name), value))
                {
                    if (!IsAdditive)
                    {
                        return false;
                    }

                    values[(category, name)] = Add(values[(category, name)], value);
                }
            }
        }

        Categories = [.. values.Keys.Select(key => key.Category).Distinct(StringComparer.Ordinal)];
        SeriesKeys = [.. values.Keys.Select(key => key.Series).Distinct(StringComparer.Ordinal)];
        if (Series is { IsTime: true })
        {
            SeriesKeys.Sort(StringComparer.Ordinal);
        }
        else if (Series is not null)
        {
            SeriesKeys = [.. SeriesKeys.OrderByDescending(key => SizeOf(Categories.Select(category => values.GetValueOrDefault((category, key)))))];
        }

        return true;
    }

    /// <summary>The first and the last day of the axis; null when the categories are not days.</summary>
    public DateRange? Days => X.Shown.Type == ColumnType.Date && Categories.Count > 0 ? new(DayOf(Categories.Min(StringComparer.Ordinal)!), DayOf(Categories.Max(StringComparer.Ordinal)!)) : null;

    /// <summary>ISO days and months sort like text.</summary>
    public void SortByTime() => Categories.Sort(StringComparer.Ordinal);

    /// <summary>
    /// Puts in the days or months that have no rows, without a value: a line must not join December with the next November as if
    /// nothing were missing. The step is the one of the data, so weeks stay weeks.
    /// </summary>
    /// <param name="max">With more points than this nothing is put in.</param>
    public void FillTime(int max)
    {
        var isMonth = X.Shown.Type == ColumnType.Month;
        var format = isMonth ? MonthFormat : DayFormat;
        var places = Categories.ConvertAll(key => DateOnly.ParseExact(key, format, CultureInfo.InvariantCulture))
            .ConvertAll(day => isMonth ? (day.Year * 12) + day.Month - 1 : day.DayNumber);
        var step = places.Zip(places.Skip(1), (a, b) => b - a).Aggregate(0, (a, b) => (int)BigInteger.GreatestCommonDivisor(a, b));
        if (step == 0 || (((places[^1] - places[0]) / step) + 1) * SeriesKeys.Count > max)
        {
            return;
        }

        var all = new List<string>();
        for (var place = places[0]; place <= places[^1]; place += step)
        {
            var day = isMonth ? new DateOnly(place / 12, (place % 12) + 1, 1) : DateOnly.FromDayNumber(place);
            all.Add(day.ToString(format, CultureInfo.InvariantCulture));
        }

        Categories = all;
    }

    /// <summary>Largest first, by the first measure.</summary>
    public void SortBySize() => Categories = [.. Categories.OrderByDescending(SizeOfCategory)];

    /// <summary>Keeps the largest categories and puts the rest together, or leaves it out when it cannot be added up (BR-ANS-E08-16).</summary>
    /// <param name="max">Categories to show, with the rest as one of them.</param>
    /// <param name="other">Name of the rest.</param>
    public OtherBucket LimitCategories(int max, string other)
    {
        var rest = Categories.Skip(IsAdditive ? max - 1 : max).ToList();
        Categories = [.. Categories.Except(rest, StringComparer.Ordinal)];
        if (IsAdditive)
        {
            foreach (var name in SeriesKeys)
            {
                values[(OtherKey, name)] = Sum(rest.Select(category => values.GetValueOrDefault((category, name))));
            }

            Categories.Add(OtherKey);
            otherLabel = other;
        }

        return new(IsAdditive, rest.Count, IsAdditive ? OtherMode.Summed : OtherMode.Dropped);
    }

    /// <summary>The same for the series.</summary>
    public void LimitSeries(int max, string other)
    {
        var rest = SeriesKeys.Skip(IsAdditive ? max - 1 : max).ToList();
        SeriesKeys = [.. SeriesKeys.Except(rest, StringComparer.Ordinal)];
        if (IsAdditive)
        {
            foreach (var category in Categories)
            {
                values[(category, OtherKey)] = Sum(rest.Select(name => values.GetValueOrDefault((category, name))));
            }

            SeriesKeys.Add(OtherKey);
            otherLabel = other;
        }
    }

    /// <summary>For the axis: names of at most 24 characters. Days and months stay in ISO form when <paramref name="iso"/> is set.</summary>
    public IReadOnlyList<string> CategoryLabels(bool iso) => [.. Categories.Select(key => iso && X.IsTime ? key : LabelOf(X, key))];

    public IReadOnlyList<ChartSeries> ToSeries() =>
        [.. SeriesKeys.Select(key => new ChartSeries(
            key == OtherKey ? "other" : SafeText.Cut(key, 64),
            Series is null ? Measures.First(measure => measure.Name == key).Label : LabelOf(Series, key),
            Series is null ? key : Measures[0].Name,
            [.. Categories.Select(category => values.GetValueOrDefault((category, key)))]))];

    /// <summary>All values of the first measure, for the rules of a chart.</summary>
    public IEnumerable<decimal> FirstMeasure() =>
        values.Where(value => Series is not null || value.Key.Series == Measures[0].Name).Select(value => value.Value).OfType<decimal>();

    /// <summary>The largest and smallest marks of the first measure, without the rest: for the text of the chart.</summary>
    public (string Label, decimal Value)[] Marks()
    {
        var categories = Categories.Where(category => category != OtherKey);
        var marks = Series is not null && !IsAdditive
            ? categories.SelectMany(category => SeriesKeys.Select(name => (Label: $"{LabelOf(X, category)} / {LabelOf(Series, name)}", Value: values.GetValueOrDefault((category, name)))))
            : categories.Select(category => (Label: LabelOf(X, category), Value: ValueOfCategory(category)));
        return [.. marks.Where(mark => mark.Value is not null).Select(mark => (mark.Label, mark.Value!.Value)).OrderByDescending(mark => mark.Value)];
    }

    /// <summary>Everything in the chart added up; null when that makes no sense.</summary>
    public decimal? Total() => IsAdditive ? Sum(Categories.Select(ValueOfCategory)) : null;

    private decimal? ValueOfCategory(string category) => Series is null
        ? values.GetValueOrDefault((category, Measures[0].Name))
        : Sum(SeriesKeys.Select(name => values.GetValueOrDefault((category, name))));

    private decimal SizeOfCategory(string category) => Series is null
        ? ValueOfCategory(category) ?? decimal.MinValue
        : SizeOf(SeriesKeys.Select(name => values.GetValueOrDefault((category, name))));

    /// <summary>What an entry is ranked by: its sum, or its largest figure when a sum makes no sense.</summary>
    private decimal SizeOf(IEnumerable<decimal?> figures) => (IsAdditive ? Sum(figures) : figures.Max()) ?? decimal.MinValue;

    private string LabelOf(ChartField field, string key)
    {
        if (key == OtherKey)
        {
            return otherLabel;
        }

        return field.Shown.Type switch
        {
            ColumnType.Month when DateOnly.TryParseExact(key, MonthFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var month) => IndianFormatter.Month(month),
            ColumnType.Date when DateOnly.TryParseExact(key, DayFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) => IndianFormatter.Date(day),
            _ => SafeText.CutCharacters(key, MaxLabel),
        };
    }

    private static DateOnly DayOf(string key) => DateOnly.ParseExact(key, DayFormat, CultureInfo.InvariantCulture);

    private static string KeyOf(ChartField field, object?[] row) =>
        TableBuilder.ValueOf(row[field.Index], field.Column, field.Shown) is string { Length: > 0 } text ? text : NoValue;

    private static decimal? Sum(IEnumerable<decimal?> figures) => figures.Aggregate((decimal?)null, Add);

    /// <summary>A figure that is missing does not count as 0.</summary>
    private static decimal? Add(decimal? a, decimal? b) => a is null ? b : b is null ? a : a + b;
}
