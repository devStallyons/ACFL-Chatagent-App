using Colorfly.Agent.Core.Conversations;
using Colorfly.Agent.Core.Results;
using Colorfly.Agent.Core.Runs.Events;

namespace Colorfly.Agent.Core.Answers;

/// <summary>
/// What a data tool gives the loop: the query that has run, its stored result, and what the catalogue knows about both.
/// The loop makes the interpretation line and the number check from it, never from words of the model.
/// </summary>
/// <param name="Spec">The query, with the handle of its result.</param>
/// <param name="View">What the model may see of the result, from <see cref="IResultStore"/>.</param>
/// <param name="Labels">Names for the interpretation line, in the language of the answer.</param>
public sealed record DataAnswer(QuerySpec Spec, ModelResultView View, QueryLabels Labels)
{
    /// <summary>For a follow-up: what <see cref="ISpecPatcher"/> gave.</summary>
    public PatchedSpec? Patched { get; init; }

    /// <summary>One entry per measure, with the scale it is shown in (FR-ANS-010).</summary>
    public IReadOnlyList<MeasureUnit> Units { get; init; } = [];

    /// <summary>Every dataset the query used, in the order of the catalogue, with its latest data date (DATA-008).</summary>
    public IReadOnlyList<DatasetDate> DataAsOf { get; init; } = [];

    /// <summary>True when no date could be read at all, not only that of one dataset.</summary>
    public bool DatesUnreadable { get; init; }

    /// <summary>
    /// True when the figures are those of a newest snapshot, for example stock, and nobody knows its day. The period of the
    /// query says nothing then.
    /// </summary>
    public bool IsDayUnknown { get; init; }

    /// <summary>The days to show; null when there are none or they are not known.</summary>
    public ResolvedTimeRange? ShownPeriod => IsDayUnknown ? null : Spec.TimeRange;

    /// <summary>The earlier days the figures are compared with, for example the same days of last month.</summary>
    public IReadOnlyList<DateRange> ComparedWith { get; init; } = [];

    /// <summary>By dataset: the days its figures stand for, when they are not those of the question (BR-AGT-E05-21).</summary>
    public IReadOnlyDictionary<string, DateRange> OwnPeriods { get; init; } = new Dictionary<string, DateRange>();

    /// <summary>
    /// The period for a title: one that is not over yet ends on the newest day with data of the first measure. The
    /// interpretation line shows the period that was asked for, with the date of the data next to it.
    /// </summary>
    public DateRange? Covered => ShownPeriod is not { } asked ? null
        : new(asked.From, DataAsOf is [{ AsOf: { } newest }, ..] && newest >= asked.From && newest < asked.To ? newest : asked.To);

    /// <summary>The KPI, and whether the user named it or the role decided.</summary>
    public KpiChoice? Kpi { get; init; }

    /// <summary>The row scope that was applied (E15); null while there is none.</summary>
    public ScopeLabel? Scope { get; init; }

    /// <summary>Cells that are empty because their base is zero, so that E08 can say why (FR-ANS-011).</summary>
    public IReadOnlyList<ZeroBase> ZeroBase { get; init; } = [];

    /// <summary>Measures without a single row in their period because their dataset is not loaded (FR-ANS-011). Their cells are empty.</summary>
    public IReadOnlyList<NotLoaded> NotLoaded { get; init; } = [];

    /// <summary>Measures whose values may be added up, for the "Other" part of a chart. Everything else may not.</summary>
    public IReadOnlyList<string> Additive { get; init; } = [];

    /// <summary>
    /// True when there is nothing to show: no rows, or only measures without loaded data. The answer is then a fixed text,
    /// whatever the model has written (FR-ANS-006).
    /// </summary>
    public bool IsEmpty => View.RowCount == 0 || IsNotLoaded;

    /// <summary>True when none of the measures has any data loaded for its period.</summary>
    public bool IsNotLoaded => NotLoaded.Count > 0 && Units.All(unit => NotLoaded.Any(missing => missing.Column == unit.Field));
}

/// <param name="Column">Name of the column.</param>
/// <param name="Reason"><c>no_target</c>, <c>no_base</c> or <c>no_sales</c>.</param>
/// <param name="Rows">Indexes of the rows, from 0.</param>
/// <param name="Days">The days the base was looked for, or null when they are not known.</param>
public sealed record ZeroBase(string Column, string Reason, IReadOnlyList<int> Rows, DateRange? Days = null);

/// <param name="Column">Name of the column.</param>
/// <param name="Dataset">Dataset without data, for example <c>secondary</c>.</param>
/// <param name="Days">The days that were asked for.</param>
public sealed record NotLoaded(string Column, string Dataset, DateRange Days)
{
    /// <summary>The newest day of the dataset that has data, when there is one: the latest period that can be offered.</summary>
    public DateOnly? NewestDay { get; init; }
}

/// <param name="Title">Title of the report, or the metrics joined with "and". For SQL of the model, its purpose.</param>
/// <param name="Measures">Labels of the measures.</param>
/// <param name="Grouping">Labels of the dimensions and of the time grain.</param>
/// <param name="Filters">Filters and parameters as the user may read them; personal data is already masked.</param>
public sealed record QueryLabels(
    string Title, IReadOnlyList<string> Measures, IReadOnlyList<string> Grouping, IReadOnlyList<FilterLabel> Filters);

/// <param name="Field">Dimension id or parameter name.</param>
/// <param name="Label">Its label.</param>
/// <param name="Op">Comparison.</param>
/// <param name="Values">Labels of the values.</param>
public sealed record FilterLabel(string Field, string Label, QueryOperator Op, IReadOnlyList<string> Values);
