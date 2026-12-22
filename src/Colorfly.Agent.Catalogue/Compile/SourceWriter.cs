using System.Data;
using System.Globalization;
using Colorfly.Agent.Catalogue.Model;
using Colorfly.Agent.Core.Conversations;
using Colorfly.Agent.Core.Language;
using Colorfly.Agent.Core.Scope;

namespace Colorfly.Agent.Catalogue.Compile;

/// <summary>
/// Writes the parts of one SELECT on one view: columns, joins, conditions and the row scope. Call the methods in the order
/// of the text, because that gives the parameters and the joins their numbers.
/// </summary>
internal sealed class SourceWriter(string view, JoinGraph graph, SqlParameters parameters)
{
    /// <summary>Alias of the view itself.</summary>
    private const string Fact = "f";

    private readonly List<(JoinEntry Join, string Left, string Alias)> joins = [];

    /// <summary>Window columns with the newest snapshot day of each key, which <see cref="Period"/> compares with.</summary>
    private readonly List<string> newest = [];

    /// <summary><c>FROM</c> and the joins that the columns and conditions written so far need.</summary>
    public IEnumerable<string> FromLines() => joins
        .Select(item => string.Create(
            CultureInfo.InvariantCulture,
            $"{(item.Join.Type == JoinType.Left ? "LEFT" : "INNER")} JOIN {Table(item.Join.To)} AS {item.Alias} ON {string.Join(" AND ", item.Join.On.Select(key => $"{item.Left}.[{key.Left}] = {item.Alias}.[{key.Right}]"))}"))
        .Prepend(newest.Count == 0
            ? $"FROM {Table(view)} AS {Fact}"
            : $"FROM (SELECT x.*, {string.Join(", ", newest)} FROM {Table(view)} AS x) AS {Fact}");

    public static string Table(string name) => $"[{name.Replace(".", "].[", StringComparison.Ordinal)}]";

    public static string Column(string name) => $"{Fact}.[{name}]";

    /// <summary>The value of a dimension; for bands, the number of the band.</summary>
    public string Dimension(DimensionEntry dimension)
    {
        var path = graph.PathTo(dimension, view) ?? throw new InvalidOperationException($"{dimension.Id} cannot be reached from {view}.");
        var alias = Fact;
        foreach (var join in path.Joins)
        {
            alias = JoinAlias(join, alias);
        }

        var column = $"{alias}.[{path.Column}]";
        if (dimension.Bands.Count == 0)
        {
            return column;
        }

        var cases = dimension.Bands.Select((band, i) => band.Below is { } below
            ? string.Create(CultureInfo.InvariantCulture, $"WHEN {column} < {below} THEN {i}")
            : string.Create(CultureInfo.InvariantCulture, $"WHEN {column} IS NOT NULL THEN {i}"));
        return $"CASE {string.Join(' ', cases)} END";
    }

    public string Filter(PlannedFilter filter)
    {
        var expression = Dimension(filter.Dimension);
        var type = filter.Dimension.Bands.Count > 0 ? new(SqlDbType.Int) : SqlType.Parse(filter.Dimension.SqlType);
        var isPattern = filter.Prefix || filter.Op == QueryOperator.Contains;
        if (isPattern)
        {
            type = type with { Size = PatternSize(type) };
        }

        var values = filter.Values.OfType<object>().ToList();
        var hasNull = values.Count < filter.Values.Count;
        var sensitive = filter.Dimension.Pii != Pii.None;
        var names = values.ConvertAll(value => parameters.Add(type, isPattern ? Pattern((string)value, filter.Prefix) : value, sensitive));
        var isNot = filter.Op is QueryOperator.NotEqual or QueryOperator.NotIn;
        var condition = filter switch
        {
            _ when names.Count == 0 => null,
            { Prefix: true } or { Op: QueryOperator.Contains } => $"{expression} LIKE {names[0]}",
            { Op: QueryOperator.AtLeast } => $"{expression} >= {names[0]}",
            { Op: QueryOperator.AtMost } => $"{expression} <= {names[0]}",
            { Op: QueryOperator.Between } => $"{expression} BETWEEN {names[0]} AND {names[1]}",
            _ when names.Count == 1 => $"{expression} {(isNot ? "<>" : "=")} {names[0]}",
            _ => $"{expression} {(isNot ? "NOT IN" : "IN")} ({string.Join(", ", names)})",
        };

        // SQL leaves out rows without a value in both directions. "Not A" includes them, unless they are excluded too.
        return (condition, isNot, hasNull) switch
        {
            (null, true, _) => $"{expression} IS NOT NULL",
            (null, false, _) => $"{expression} IS NULL",
            (_, true, true) => $"{condition} AND {expression} IS NOT NULL",
            (_, true, false) or (_, false, true) => $"({condition} OR {expression} IS NULL)",
            _ => condition,
        };
    }

    public string Fixed(FixedCondition condition)
    {
        var type = SqlType.Parse(condition.SqlType);
        var value = type.Read(condition.Value) ?? throw new InvalidOperationException($"{condition.Value} is not a {condition.SqlType}.");
        var op = condition.Op switch
        {
            ConditionOperator.Eq => "=",
            ConditionOperator.Ne => "<>",
            ConditionOperator.Gt => ">",
            ConditionOperator.Gte => ">=",
            ConditionOperator.Lt => "<",
            _ => "<=",
        };
        return $"{Column(condition.Column)} {op} {parameters.Add(type, value)}";
    }

    /// <summary>The rows of the period.</summary>
    /// <param name="time">The time column.</param>
    /// <param name="period">The days.</param>
    /// <param name="snapshotDay">For a snapshot: its day, when it is already known.</param>
    public string Period(TimeDimensionEntry time, ResolvedTimeRange period, DateOnly? snapshotDay)
    {
        var column = Column(time.Column);
        switch (time.Mode)
        {
            case TimeMode.Range:
                return $"{column} >= {parameters.Add(period.From)} AND {column} < {parameters.Add(DateResolver.EndExclusive(period))}";
            case TimeMode.MonthText:
                return $"{column} >= {Month(period.From)} AND {column} <= {Month(period.To)}";
            default:
                if (snapshotDay is { } day && time.SnapshotKey is null)
                {
                    return $"{column} = {parameters.Add(day)}";
                }

                var end = parameters.Add(DateResolver.EndExclusive(period));
                if (time.SnapshotKey is { } key && string.Equals(time.View, view, StringComparison.OrdinalIgnoreCase))
                {
                    // The newest statement of each key in one reading of the view: a lookup per row took 55 s for a
                    // large area of sty_bsb, the window 1.5 s. Rows without a key have no newest day and drop out, as before.
                    var name = string.Create(CultureInfo.InvariantCulture, $"colorfly_newest_{newest.Count + 1}");
                    newest.Add($"MAX(CASE WHEN x.[{time.Column}] < {end} AND x.[{key}] IS NOT NULL THEN x.[{time.Column}] END) OVER (PARTITION BY x.[{key}]) AS [{name}]");
                    return $"{column} = {Fact}.[{name}]";
                }

                var sameKey = time.SnapshotKey is { } other ? $"s.[{other}] = {Column(other)} AND " : "";
                return $"{column} = (SELECT MAX(s.[{time.Column}]) FROM {Table(time.View)} AS s WHERE {sameKey}s.[{time.Column}] < {end})";
        }

        string Month(DateOnly date) => parameters.Add(SqlType.Parse(time.SqlType), date.ToString("yyyy-MM", CultureInfo.InvariantCulture));
    }

    /// <summary>The first day of the week, month and so on.</summary>
    public static string Grain(TimeDimensionEntry time, TimeGrain grain) =>
        TimeGrains.Sql(grain, time.Mode == TimeMode.MonthText ? $"TRY_CONVERT(date, {Column(time.Column)} + '-01', 23)" : Column(time.Column));

    /// <summary>The rows the user may see; null for all. No codes give no rows (FR-SEC-013).</summary>
    public string? Scope(ScopeRule rule, HierarchyScope scope)
    {
        if (rule.Mode == ScopeMode.Unscoped || scope.All)
        {
            return null;
        }

        var key = rule.KeyType switch
        {
            ScopeKeyType.Dealer => ScopeKey.Dealer,
            ScopeKeyType.AccessoryDealer => ScopeKey.AccessoryDealer,
            ScopeKeyType.Mdd => ScopeKey.Mdd,
            _ => throw new InvalidOperationException("A scope column needs a key type."),
        };
        return $"{Column(rule.Column!)} IN (SELECT [value] FROM OPENJSON({parameters.AddScope(scope, key)}))";
    }

    /// <summary>The key type of the catalogue for a key of <c>schema/ai-views.yaml</c>.</summary>
    public static ScopeKeyType KeyTypeOf(ScopeKey key) => key switch
    {
        ScopeKey.Dealer => ScopeKeyType.Dealer,
        ScopeKey.AccessoryDealer => ScopeKeyType.AccessoryDealer,
        ScopeKey.Mdd => ScopeKeyType.Mdd,
        _ => throw new ArgumentOutOfRangeException(nameof(key), key, null),
    };

    private string JoinAlias(JoinEntry join, string left)
    {
        if (joins.Find(item => item.Join == join && item.Left == left) is { Alias: { } known })
        {
            return known;
        }

        var alias = string.Create(CultureInfo.InvariantCulture, $"d{joins.Count + 1}");
        joins.Add((join, left, alias));
        return alias;
    }

    /// <summary>
    /// Room for a pattern of a value as long as the column: each sign can become three, and two % come on top. SqlClient
    /// cuts a longer value without a word.
    /// </summary>
    private static int? PatternSize(SqlType type)
    {
        var most = type.Type == SqlDbType.VarChar ? 8_000 : 4_000;
        return type.Size is { } size and > 0 && (3 * size) + 2 <= most ? (3 * size) + 2 : -1;
    }

    /// <summary>The text with its wildcards taken as they are.</summary>
    public static string Pattern(string text, bool prefix)
    {
        var escaped = text.Replace("[", "[[]", StringComparison.Ordinal).Replace("%", "[%]", StringComparison.Ordinal).Replace("_", "[_]", StringComparison.Ordinal);
        return prefix ? escaped + "%" : $"%{escaped}%";
    }
}
