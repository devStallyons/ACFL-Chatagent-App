using System.Globalization;
using System.Text.Json;
using Colorfly.Agent.Catalogue.Compile;
using Colorfly.Agent.Catalogue.Model;
using Colorfly.Agent.Core.Answers;
using Colorfly.Agent.Core.Language;
using Colorfly.Agent.Core.Queries;
using Colorfly.Agent.Core.Results;

namespace Colorfly.Agent.Catalogue.Running;

/// <summary>Turns the rows of a compiled query into rows for the user. Used for one query only.</summary>
internal sealed class ResultShaper(IReadOnlyList<OutputColumn> columns, ReplyLanguage language) : IRowShaper
{
    private const int MoneyDigits = 2;
    private const int PercentDigits = 4;

    private readonly int[] shown = [.. Enumerable.Range(0, columns.Count).Where(i => columns[i].FlagOf is null)];
    private readonly HashSet<string> notLoaded = [.. columns.Where(column => column.NotLoaded is not null).Select(column => column.Name)];
    private readonly Dictionary<string, List<int>> zeroRows = new(StringComparer.Ordinal);
    private int rows;

    /// <summary>The cells without a base (BR-CAT-E06-16). Complete after the last row.</summary>
    public IReadOnlyList<ZeroBase> ZeroBase =>
        [.. columns.Where(column => zeroRows.ContainsKey(column.IsTarget ? column.Name : column.FlagOf ?? ""))
            .Select(column => new ZeroBase(
                column.FlagOf ?? column.Name,
                JsonNamingPolicy.SnakeCaseLower.ConvertName((column.ZeroBaseReason ?? ZeroBaseReason.NoTarget).ToString()),
                zeroRows[column.FlagOf ?? column.Name],
                column.BaseDays is { } days ? new(days.From, days.To) : null))];

    public IReadOnlyList<ResultColumn> Start(IReadOnlyList<DatabaseColumn> database)
    {
        if (!database.Select(column => column.Name).SequenceEqual(columns.Select(column => column.Name), StringComparer.OrdinalIgnoreCase))
        {
            throw new QueryFailedException(QueryFailure.Drift, "The database has other columns than the catalogue says.");
        }

        return [.. shown.Select(i => new ResultColumn(columns[i].Name, columns[i].Label.In(language), columns[i].ResultType, columns[i].Unit, columns[i].Pii) { PiiKind = columns[i].PiiKind })];
    }

    public object?[] Shape(object?[] row)
    {
        for (var i = 0; i < columns.Count; i++)
        {
            var column = columns[i];
            var figure = column.FlagOf ?? column.Name;
            if (!notLoaded.Contains(figure)
                && (column.FlagOf is not null ? Convert.ToInt32(row[i], CultureInfo.InvariantCulture) == 1 : column.IsTarget && IsUnset(row[i])))
            {
                zeroRows.TryAdd(figure, []);
                zeroRows[figure].Add(rows);
            }
        }

        rows++;
        return Array.ConvertAll(shown, i => ValueOf(columns[i], row[i]));
    }

    private object? ValueOf(OutputColumn column, object? value)
    {
        if (column.NotLoaded is not null || (column.IsTarget && IsUnset(value)))
        {
            return null; // the view gives 0 for what is not there
        }

        if (value is null or DBNull or "")
        {
            return column.NullLabel?.In(language);
        }

        if (column.Bands.Count > 0)
        {
            return column.Bands[Convert.ToInt32(value, CultureInfo.InvariantCulture)].Label;
        }

        return column.Type switch
        {
            // Several quantities are stored as float, so a sum can be 4.999999.
            FieldType.Int => decimal.Round(NumberOf(value), 0, MidpointRounding.AwayFromZero),
            FieldType.Percent => decimal.Round(NumberOf(value), PercentDigits, MidpointRounding.AwayFromZero),
            FieldType.Currency or FieldType.Decimal => decimal.Round(NumberOf(value) * column.Factor, MoneyDigits, MidpointRounding.AwayFromZero),
            FieldType.Bool when column.NullLabel is not null => (language, value) switch
            {
                (ReplyLanguage.Hindi, true) => "हाँ",
                (ReplyLanguage.Hindi, _) => "नहीं",
                (_, true) => "Yes",
                _ => "No",
            },
            _ => value,
        };
    }

    private static bool IsUnset(object? value) => value is null or DBNull || NumberOf(value) == 0;

    private static decimal NumberOf(object value)
    {
        try
        {
            return Convert.ToDecimal(value, CultureInfo.InvariantCulture);
        }
        catch (OverflowException)
        {
            throw new QueryFailedException(QueryFailure.Sql, "A figure is too large.");
        }
    }
}
