using System.Data;
using System.Globalization;
using Colorfly.Agent.Catalogue.Model;
using Colorfly.Agent.Core.Answers;
using Colorfly.Agent.Core.Conversations;
using Colorfly.Agent.Core.Runs.Events;

namespace Colorfly.Agent.Catalogue.Compile;

/// <summary>
/// Writes the query for a plan (E06 §3.2.1). A pure function: the same plan always gives the same text. All names come from
/// the catalogue, whose schema checks them, and every value is a parameter.
/// </summary>
/// <remarks>
/// Figures of one view and one scope column are read in one pass. When there are several, each is added up in a query of
/// its own, and the sums are put together by the grouping columns. A join of the views would count rows more than once.
/// </remarks>
internal sealed class MetricCompiler(CatalogueContent content, JoinGraph graph)
{
    public const string FlagSuffix = "__zb";

    private const string TargetKpi = "target";

    private const string Percent = "%";
    private const string Union = "u";

    public CompiledQuery Compile(QueryPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        return new Writer(content, graph, plan).Write();
    }

    /// <summary>A column added up over one period: what every figure is made of.</summary>
    private sealed record Term(MetricEntry Metric, PeriodKind Kind)
    {
        public string Name => Kind switch
        {
            PeriodKind.Current => Metric.Id,
            PeriodKind.Last30Days => Metric.Id + "__30d",
            _ => $"{Metric.Id}__{Kind.ToString().ToLowerInvariant()}",
        };
    }

    /// <summary>What can be read in one pass.</summary>
    private sealed record Source(string View, string TimeDimension, ScopeRule? Scope);

    private sealed class Writer(CatalogueContent content, JoinGraph graph, QueryPlan plan)
    {
        private readonly CatalogueContent content = content;
        private readonly QueryPlan plan = plan;
        private readonly SqlParameters parameters = new();
        private readonly List<OutputColumn> columns = [];
        private readonly string? grainColumn = TimeGrains.ColumnOf(plan.Grain);
        private Dictionary<string, DateRange> ownPeriods = [];

        public CompiledQuery Write()
        {
            ownPeriods = OwnPeriods();
            var sources = plan.Metrics.SelectMany(TermsOf).Distinct().GroupBy(SourceOf).ToList();
            var sql = sources.Count == 1 ? WriteOne(sources[0].Key, [.. sources[0]]) : WriteUnion(sources);
            return new(sql, parameters.All, columns) { ComparedWith = ComparedWith(), OwnPeriods = ownPeriods, IsDayUnknown = IsDayUnknown() };
        }

        private bool IsDayUnknown() => plan.Metrics.SelectMany(TermsOf)
            .All(term => content.TimeDimensions[term.Metric.TimeDimension].Mode == TimeMode.Snapshot && plan.Periods.DataDate(term.Metric) is null);

        private List<DateRange> ComparedWith() =>
            [.. plan.Metrics.SelectMany(TermsOf).Where(term => term.Kind is PeriodKind.Lmtd or PeriodKind.Lymtd or PeriodKind.Lytd).Select(DaysOf).Distinct()];

        /// <summary>Only for figures that add up days: a snapshot is the state of its data date, which is shown anyway.</summary>
        private Dictionary<string, DateRange> OwnPeriods()
        {
            var shown = plan.Periods.Shown();
            return plan.Metrics.SelectMany(TermsOf)
                .Where(term => term.Kind == PeriodKind.Current && content.TimeDimensions[term.Metric.TimeDimension].Mode == TimeMode.Range)
                .DistinctBy(term => term.Metric.FreshnessDataset[0])
                .Where(term => DaysOf(term) != new DateRange(shown.From, shown.To))
                .ToDictionary(term => term.Metric.FreshnessDataset[0], DaysOf, StringComparer.Ordinal);
        }

        private DateRange DaysOf(Term term)
        {
            var days = plan.Periods.Of(term.Metric, term.Kind);
            return new(days.From, days.To);
        }

        private string WriteOne(Source source, List<Term> terms)
        {
            var writer = new SourceWriter(source.View, graph, parameters);
            var body = new SourceBody(this, writer, source, terms);
            var groups = body.Groups();
            AddGroupColumns();
            var select = groups.Select((sql, i) => $"{sql} AS [{columns[i].Name}]").Concat(Figures(body.Aggregate)).ToList();
            var where = body.Where();
            return Join([
                .. Select($"SELECT TOP ({Number(plan.MaxRows + 1)})", select),
                .. writer.FromLines(),
                .. where,
                .. GroupBy(groups),
                .. OrderBy(),
            ]) + ";";
        }

        private string WriteUnion(List<IGrouping<Source, Term>> sources)
        {
            AddGroupColumns();
            var groups = columns.ConvertAll(column => $"{Union}.[{column.Name}]");

            // The figures come first in the text, so that their parameters get the first numbers.
            var select = groups.Select((sql, i) => $"{sql} AS [{columns[i].Name}]")
                .Concat(Figures(term => $"SUM({Union}.[{term.Name}])")).ToList();
            var all = sources.SelectMany(source => source).ToList();
            var lines = Select($"SELECT TOP ({Number(plan.MaxRows + 1)})", select).Append("FROM (").ToList();
            foreach (var source in sources)
            {
                var writer = new SourceWriter(source.Key.View, graph, parameters);
                var body = new SourceBody(this, writer, source.Key, [.. source]);
                var inner = body.Groups();
                var values = inner.Select((sql, i) => $"{sql} AS [{columns[i].Name}]")
                    .Concat(all.Select(term => $"{(source.Contains(term) ? body.Aggregate(term) : "NULL")} AS [{term.Name}]")).ToList();
                var where = body.Where();
                if (source.Key != sources[0].Key)
                {
                    lines.Add("    UNION ALL");
                }

                lines.AddRange(Select("SELECT", values).Concat(writer.FromLines()).Concat(where).Concat(GroupBy(inner)).Select(line => "    " + line));
            }

            return Join([.. lines, $") AS {Union}", .. GroupBy(groups), .. OrderBy()]) + ";";
        }

        /// <summary>The columns of every metric: first what it is made of, then the metric itself.</summary>
        private List<string> Figures(Func<Term, string> aggregate)
        {
            var figures = new List<string>();
            foreach (var metric in plan.Metrics)
            {
                var terms = TermsOf(metric).ToList();
                foreach (var term in terms.Where(term => !columns.Exists(column => column.Name == term.Name)))
                {
                    columns.Add(ColumnOf(term));
                    figures.Add($"{aggregate(term)} AS [{term.Name}]");
                }

                if (metric.Derived is not { } derived)
                {
                    continue;
                }

                var (value, divisor) = Derive(metric, derived, terms.ConvertAll(term => aggregate(term)));
                columns.Add(new(metric.Id, metric.Title, metric.Type)
                {
                    Unit = UnitOf(metric),
                    IsMeasure = true,
                    PiiKind = metric.Pii.KindOf(),
                    NotLoaded = FindNotLoaded(metric, derived, columns),

                    // A sum or difference of lakh is in lakh; the catalogue check makes it the scale of the metric.
                    Factor = FactorOf(metric.UnitScale),
                });
                figures.Add($"{value} AS [{metric.Id}]");
                if (divisor is not null)
                {
                    columns.Add(new(metric.Id + FlagSuffix, metric.Title, FieldType.Int) { FlagOf = metric.Id, ZeroBaseReason = metric.ZeroBaseReason, BaseDays = BaseDaysOf(metric) });
                    figures.Add($"CASE WHEN COALESCE({divisor}, 0) = 0 THEN 1 ELSE 0 END AS [{metric.Id}{FlagSuffix}]");
                }
            }

            return figures;
        }

        /// <summary>The calculation, and what it divides by.</summary>
        private (string Value, string? Divisor) Derive(MetricEntry metric, DerivedMetric derived, List<string> terms)
        {
            // Nothing sold is a figure too: without COALESCE, a dealer who stopped buying would have no growth instead of -100 %.
            var first = $"COALESCE({terms[0]}, 0)";
            var factor = metric.Type == FieldType.Percent ? " * 100" : "";

            // Multiply before dividing: a quotient is cut after six digits, and 18 pieces at one a month would last 540.01 days.
            switch (derived.Op)
            {
                case DerivedOp.Ratio:
                    return ($"{Exact(first)}{factor} / NULLIF({terms[1]}, 0)", terms[1]);
                case DerivedOp.ShareOfTotal:
                    var total = $"SUM({terms[0]}) OVER ()";
                    return ($"{Exact(first)}{factor} / NULLIF({total}, 0)", total);
                case DerivedOp.PeriodGrowth:
                    return ($"({Exact(first)} - {terms[1]}) * 100 / NULLIF({terms[1]}, 0)", terms[1]);
                case DerivedOp.Projection:
                    var (elapsed, inMonth) = plan.Periods.MonthOf(InputOf(derived, 0));
                    var whole = new SqlType(SqlDbType.Int);
                    var days = parameters.Add(whole, elapsed);
                    return ($"{Exact(first)} * {parameters.Add(whole, inMonth)} / NULLIF({days}, 0)", days);
                case DerivedOp.StockCover:
                    return ($"{Exact(first)} * {Number(Periods.CoverDays)} / NULLIF({terms[1]}, 0)", terms[1]);
                case DerivedOp.RunRate:
                    // Without a target or without a day left there is no rate; a target that is reached needs nothing more.
                    var (passed, monthDays) = plan.Periods.MonthOf(InputOf(derived, 0));
                    var left = parameters.Add(new SqlType(SqlDbType.Int), monthDays - passed);
                    var open = $"NULLIF({terms[1]}, 0) - {first}";
                    return ($"CASE WHEN {open} < 0 THEN 0 ELSE {Exact(open)} / NULLIF({left}, 0) END", terms[1]);
                default:
                    var signs = derived.Op == DerivedOp.Difference ? [1, -1] : derived.Inputs.Select(input => input.Sign).ToArray();
                    var sum = string.Concat(terms.Select((term, i) => $"{(signs[i] < 0 ? " - " : i == 0 ? "" : " + ")}COALESCE({term}, 0)"));
                    return (sum.TrimStart(), null);
            }
        }

        /// <summary>
        /// A figure is unknown when the first input is not loaded; a sum or difference also when any other one is not. What
        /// is divided by and not there is a zero base, which has its own words.
        /// </summary>
        private NotLoaded? FindNotLoaded(MetricEntry metric, DerivedMetric derived, List<OutputColumn> terms) =>
            TermsOf(metric).Take(derived.HasBase ? 1 : derived.Inputs.Count)
                .Select(term => terms.Find(column => column.Name == term.Name)?.NotLoaded)
                .FirstOrDefault(missing => missing is not null) is { } missing ? missing with { Column = metric.Id } : null;

        /// <summary>The days of the comparison, of the 30-day average, or of the question.</summary>
        private ResolvedTimeRange BaseDaysOf(MetricEntry metric)
        {
            var term = TermsOf(metric).Last();
            return plan.Periods.Of(term.Metric, term.Kind);
        }

        private IEnumerable<Term> TermsOf(MetricEntry metric)
        {
            if (metric.Derived is not { } derived)
            {
                return [new(metric, PeriodKind.Current)];
            }

            return derived.Op switch
            {
                DerivedOp.PeriodGrowth => [new(InputOf(derived, 0), PeriodKind.Current), new(InputOf(derived, 0), CompareWith(derived))],
                DerivedOp.StockCover => [new(InputOf(derived, 0), PeriodKind.Current), new(InputOf(derived, 1), PeriodKind.Last30Days)],
                _ => derived.Inputs.Select((_, i) => new Term(InputOf(derived, i), PeriodKind.Current)),
            };
        }

        private MetricEntry InputOf(DerivedMetric derived, int index) => content.Metrics[derived.Inputs[index].Metric];

        private static PeriodKind CompareWith(DerivedMetric derived) => derived.CompareTo switch
        {
            CompareTo.Lmtd => PeriodKind.Lmtd,
            CompareTo.Lymtd => PeriodKind.Lymtd,
            _ => PeriodKind.Lytd,
        };

        /// <summary>Who sees all rows needs no scope column, so more figures fit into one pass.</summary>
        private Source SourceOf(Term term) =>
            new(term.Metric.BaseView, term.Metric.TimeDimension, plan.Scope.All ? null : term.Metric.ScopeColumn);

        private OutputColumn ColumnOf(Term term)
        {
            var metric = term.Metric;
            var mode = content.TimeDimensions[metric.TimeDimension].Mode;
            var column = new OutputColumn(term.Name, metric.Title, metric.Type)
            {
                Unit = UnitOf(metric),
                IsMeasure = true,
                PiiKind = metric.Pii.KindOf(),
                NotLoaded = plan.Periods.FindNotLoaded(metric, term.Kind, mode, term.Name),
                IsTarget = metric.Kpi == TargetKpi,

                // The stock of two days is not twice the stock.
                IsAdditive = metric.Type != FieldType.Percent && metric.Expression!.Aggregate is Model.Aggregate.Sum or Model.Aggregate.Count
                    && (mode != TimeMode.Snapshot || plan.Grain == TimeGrain.None),
                Factor = FactorOf(metric.UnitScale),
            };

            // The days of the question are in the title; a header has days only when they are others.
            if (term.Kind == PeriodKind.Current && (mode != TimeMode.Range || !ownPeriods.ContainsKey(metric.FreshnessDataset[0])))
            {
                return column;
            }

            var days = Periods.Text(plan.Periods.Of(metric, term.Kind));
            return column with { Label = new() { En = $"{metric.Title.En} ({days.En})", Hi = metric.Title.Hi is { } hi ? $"{hi} ({days.Hi})" : null } };
        }

        private void AddGroupColumns()
        {
            columns.AddRange(plan.Dimensions.Select(dimension => new OutputColumn(dimension.Id, dimension.Title, TypeOf(dimension))
            {
                Bands = dimension.Bands,
                NullLabel = dimension.NullLabel,
                PiiKind = dimension.Pii.KindOf(),
            }));
            if (grainColumn is not null)
            {
                columns.Add(new(grainColumn, TimeGrains.LabelOf(plan.Grain), FieldType.Date));
            }
        }

        /// <summary>What a stored value is multiplied by to give rupees.</summary>
        private static decimal FactorOf(UnitScale scale) => scale switch { UnitScale.InrLakh => 100_000, UnitScale.InrCrore => 10_000_000, _ => 1 };

        private static IEnumerable<string> GroupBy(List<string> groups) =>
            groups.Count > 0 ? [$"GROUP BY {string.Join(", ", groups)}"] : ["HAVING COUNT_BIG(*) > 0"]; // no rows found gives no row, not a row of NULLs

        private IEnumerable<string> OrderBy()
        {
            var groups = plan.Dimensions.Select(dimension => dimension.Id).Concat(grainColumn is null ? [] : [grainColumn]);
            var sorted = plan.Sort.Select(sort => sort.Field).ToHashSet(StringComparer.Ordinal);
            var order = plan.Sort.Select(sort => $"[{sort.Field}] {(sort.Direction == SortDirection.Descending ? "DESC" : "ASC")}")
                .Concat(groups.Where(name => !sorted.Contains(name)).Select(name => $"[{name}] ASC")).ToList();
            return order.Count > 0 ? [$"ORDER BY {string.Join(", ", order)}"] : [];
        }

        private static string? UnitOf(MetricEntry metric) => metric.Type == FieldType.Percent ? Percent : metric.Unit;

        /// <summary>The columns and conditions of one source.</summary>
        private sealed class SourceBody
        {
            private readonly Writer owner;
            private readonly SourceWriter writer;
            private readonly Source source;
            private readonly TimeDimensionEntry time;
            private readonly List<Term> terms;
            private readonly Dictionary<ResolvedTimeRange, string> conditions = [];

            public SourceBody(Writer owner, SourceWriter writer, Source source, List<Term> terms)
            {
                (this.owner, this.writer, this.source, this.terms) = (owner, writer, source, terms);
                time = owner.content.TimeDimensions[source.TimeDimension];
            }

            /// <summary>With several periods, every figure takes its own days out of all that are read.</summary>
            private bool HasSeveralPeriods => terms.Exists(term => PeriodOf(term) != PeriodOf(terms[0]));

            public List<string> Groups()
            {
                var groups = owner.plan.Dimensions.Select(writer.Dimension).ToList();
                return owner.plan.Grain == TimeGrain.None ? groups : [.. groups, SourceWriter.Grain(time, owner.plan.Grain)];
            }

            public string Aggregate(Term term)
            {
                var expression = term.Metric.Expression!;
                var column = expression.Column == "*" ? null : SourceWriter.Column(expression.Column);
                var rows = (HasSeveralPeriods ? [ConditionOf(term)] : Array.Empty<string>()).Concat(expression.Where.Select(writer.Fixed)).ToList();
                var value = rows.Count == 0 ? column ?? "*" : $"CASE WHEN {string.Join(" AND ", rows)} THEN {column ?? "1"} END";
                return expression.Aggregate switch
                {
                    Model.Aggregate.Sum => $"SUM({value})",
                    Model.Aggregate.Avg => $"AVG({value})",
                    Model.Aggregate.Min => $"MIN({value})",
                    Model.Aggregate.Max => $"MAX({value})",
                    Model.Aggregate.CountDistinct => $"COUNT(DISTINCT {value})",
                    _ => $"COUNT_BIG({value})",
                };
            }

            public List<string> Where()
            {
                var periods = terms.Select(ConditionOf).Distinct(StringComparer.Ordinal).ToList();
                var rows = new List<string> { periods.Count == 1 ? periods[0] : $"({string.Join(" OR ", periods.Select(period => $"({period})"))})" };
                rows.AddRange(owner.plan.Filters.Select(writer.Filter));
                if (writer.Scope(terms[0].Metric.ScopeColumn, owner.plan.Scope) is { } scope)
                {
                    rows.Add(scope);
                }

                return [.. rows.Select((row, i) => (i == 0 ? "WHERE " : "  AND ") + row)];
            }

            private string ConditionOf(Term term)
            {
                var period = PeriodOf(term);
                if (!conditions.TryGetValue(period, out var condition))
                {
                    conditions[period] = condition = writer.Period(time, period, owner.plan.Periods.SnapshotDay(term.Metric));
                }

                return condition;
            }

            private ResolvedTimeRange PeriodOf(Term term) => owner.plan.Periods.Of(term.Metric, term.Kind);
        }
    }

    internal static FieldType TypeOf(DimensionEntry dimension) => SqlType.Parse(dimension.SqlType) switch
    {
        { IsText: true } => FieldType.String,
        { Type: SqlDbType.Date } => FieldType.Date,
        { Type: SqlDbType.DateTime2 } => FieldType.Datetime,
        { Type: SqlDbType.Bit } => FieldType.Bool,
        { Type: SqlDbType.Int or SqlDbType.BigInt } => FieldType.Int,
        _ => FieldType.Decimal,
    };

    /// <summary>Not a float, whose last digits depend on the order of the rows.</summary>
    private static string Exact(string value) => $"CAST({value} AS decimal(38,6))";

    internal static IEnumerable<string> Select(string head, IReadOnlyList<string> items) =>
        items.Select((item, i) => $"    {item}{(i < items.Count - 1 ? "," : "")}").Prepend(head);

    internal static string Join(IEnumerable<string> lines) => string.Join('\n', lines);

    internal static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);
}
