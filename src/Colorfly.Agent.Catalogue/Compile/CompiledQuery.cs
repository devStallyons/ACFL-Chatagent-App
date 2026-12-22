using Colorfly.Agent.Catalogue.Model;
using Colorfly.Agent.Core.Answers;
using Colorfly.Agent.Core.Conversations;
using Colorfly.Agent.Core.Queries;
using Colorfly.Agent.Core.Runs.Events;

namespace Colorfly.Agent.Catalogue.Compile;

/// <param name="Sql">T-SQL without any value in it.</param>
/// <param name="Parameters">In the order of the text.</param>
/// <param name="Columns">All columns of the query, also the hidden ones.</param>
internal sealed record CompiledQuery(string Sql, IReadOnlyList<QueryParameter> Parameters, IReadOnlyList<OutputColumn> Columns)
{
    /// <summary>
    /// The statement as it is run, after the guard has checked <see cref="Sql"/>. Its plan does not depend on the values of
    /// the first run: the plan made for the few rows of an empty month took 28 s for a full one instead of 0.4 s (sty_bsb,
    /// 2026-12-17). The plan stays cached, unlike with RECOMPILE. The guard refuses hints in SQL of the model.
    /// </summary>
    public string Text => (Sql.EndsWith(';') ? Sql[..^1] : Sql)
        + (WithoutLoopJoins ? "\nOPTION (HASH JOIN, MERGE JOIN, OPTIMIZE FOR UNKNOWN);" : "\nOPTION (OPTIMIZE FOR UNKNOWN);");

    /// <summary>Run with loop joins forbidden: see <see cref="Running.LoopJoins"/>.</summary>
    public bool WithoutLoopJoins { get; init; }

    /// <summary>All figures are those of a newest snapshot whose day is not known.</summary>
    public bool IsDayUnknown { get; init; }

    /// <summary>The earlier days the figures are compared with.</summary>
    public IReadOnlyList<DateRange> ComparedWith { get; init; } = [];

    /// <summary>By dataset: its days, when they are not those of the query because its data ends on another day.</summary>
    public IReadOnlyDictionary<string, DateRange> OwnPeriods { get; init; } = new Dictionary<string, DateRange>();
}

/// <param name="Name">Name in the query.</param>
/// <param name="Label">Header.</param>
/// <param name="Type">Type of the values.</param>
internal sealed record OutputColumn(string Name, LocalText Label, FieldType Type)
{
    /// <summary>For a figure: <c>INR</c>, <c>units</c>, <c>%</c> or <c>days</c>. Null for a grouping column.</summary>
    public string? Unit { get; init; }

    public bool IsMeasure { get; init; }

    /// <summary>The kind of personal data of the values; null for none.</summary>
    public Core.Privacy.PiiKind? PiiKind { get; init; }

    public bool Pii => PiiKind is not null;

    /// <summary>Set when the values are numbers of these bands.</summary>
    public IReadOnlyList<Band> Bands { get; init; } = [];

    /// <summary>Shown instead of NULL.</summary>
    public LocalText? NullLabel { get; init; }

    /// <summary>For a hidden column that is 1 when the base of this figure is zero.</summary>
    public string? FlagOf { get; init; }

    public ZeroBaseReason? ZeroBaseReason { get; init; }

    /// <summary>For a flag: the days its base was looked for.</summary>
    public ResolvedTimeRange? BaseDays { get; init; }

    /// <summary>Set when the dataset of the figure has nothing in its period: then the figure is unknown, not 0 (FR-ANS-011).</summary>
    public NotLoaded? NotLoaded { get; init; }

    /// <summary>For a target: 0 and NULL both mean that nobody has set one, so the cell stays empty (FR-ANS-011).</summary>
    public bool IsTarget { get; init; }

    /// <summary>True when the values of several rows may be added up.</summary>
    public bool IsAdditive { get; init; }

    /// <summary>Turns the stored unit into rupees (BR-ANS-E08-45).</summary>
    public decimal Factor { get; init; } = 1;

    public ColumnType ResultType => Bands.Count > 0 ? ColumnType.Text : Type switch
    {
        FieldType.Int => ColumnType.WholeNumber,
        FieldType.Decimal or FieldType.Currency or FieldType.Percent => ColumnType.DecimalNumber,
        FieldType.Date => ColumnType.Date,
        FieldType.Datetime => ColumnType.DateTime,
        FieldType.Bool when NullLabel is null => ColumnType.Boolean,
        _ => ColumnType.Text,
    };
}
