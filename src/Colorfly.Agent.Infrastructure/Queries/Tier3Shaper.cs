using System.Globalization;
using Colorfly.Agent.Core.Privacy;
using Colorfly.Agent.Core.Queries;
using Colorfly.Agent.Core.Results;
using Colorfly.Agent.Core.Runs.Events;

namespace Colorfly.Agent.Infrastructure.Queries;

/// <summary>Takes the columns of model SQL as they are: the dry run has already checked them.</summary>
/// <param name="readsPersonalData">
/// All text columns then count as personal data, because a column can have any new name. A column with the name of a
/// personal-data column of a view it reads has that kind; every other one is <c>other</c> (E15 §3.4 step 1, fail safe).
/// </param>
/// <param name="kinds">The kinds of the personal-data columns of the views it reads, by column name.</param>
internal sealed class Tier3Shaper(bool readsPersonalData, IReadOnlyDictionary<string, PiiKind>? kinds = null) : IRowShaper
{
    private static readonly TimeSpan IndiaOffset = TimeSpan.FromMinutes(330);

    private IReadOnlyList<ResultColumn> result = [];

    public IReadOnlyList<ResultColumn> Start(IReadOnlyList<DatabaseColumn> columns) => result =
    [
        .. columns.Select(column => ResultTypes.Of(column.SqlType) is { } type
            ? new ResultColumn(column.Name, ColumnTitle.Of(column.Name), type, null, IsPersonal(column.Name, type))
            {
                PiiKind = IsPersonal(column.Name, type) ? kinds?.GetValueOrDefault(column.Name, PiiKind.Other) ?? PiiKind.Other : null,
            }
            : throw QueryErrors.Failure(QueryFailure.Sql, null)),
    ];

    /// <summary>The personal-data columns of the views and their kinds; a name of two kinds is <c>other</c>.</summary>
    public static IReadOnlyDictionary<string, PiiKind> KindsOf(IEnumerable<string> viewNames, IAiViews views)
    {
        var kinds = new Dictionary<string, PiiKind>(StringComparer.OrdinalIgnoreCase);
        foreach (var column in viewNames.Select(views.Find).OfType<AiView>().SelectMany(view => view.Columns))
        {
            if (PiiKinds.Parse(column.Pii) is { } kind)
            {
                kinds[column.Name] = kinds.TryGetValue(column.Name, out var other) && other != kind ? PiiKind.Other : kind;
            }
        }

        return kinds;
    }

    private bool IsPersonal(string name, ColumnType type) => readsPersonalData && (type == ColumnType.Text || kinds?.ContainsKey(name) == true);

    public object?[] Shape(object?[] row)
    {
        for (var i = 0; i < row.Length; i++)
        {
            row[i] = row[i] switch
            {
                // The tenant databases have Indian time; stored results have UTC.
                DateTime time when result[i].Type == ColumnType.DateTime => DateTime.SpecifyKind(time - IndiaOffset, DateTimeKind.Utc),
                TimeSpan time => time.ToString("c", CultureInfo.InvariantCulture),
                var value => value,
            };
        }

        return row;
    }
}
