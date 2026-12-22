using System.Globalization;
using Colorfly.Agent.Catalogue.Compile;
using Colorfly.Agent.Catalogue.Model;
using Colorfly.Agent.Core.Conversations;
using Colorfly.Agent.Core.Runs.Events;

namespace Colorfly.Agent.Catalogue.Specs;

/// <summary>
/// Checks a query against the catalogue and gives its one canonical form (E06 §3.2, BR-CAT-E06-03, 06, 07, 08). Pure: whether
/// a value exists in the database is checked later. Every problem is a <see cref="SpecException"/>.
/// </summary>
internal sealed class SpecChecker(CatalogueView view)
{
    public const int MaxRows = 5_000;

    private const int MaxMetrics = 5;
    private const int MaxDimensions = 3;
    private const int MaxFilters = 10;
    private const int DefaultSpanDays = 400;
    private const int MaxOptions = 20;

    public QuerySpec Check(QuerySpec spec)
    {
        var checkedSpec = spec.Kind switch
        {
            SpecKind.Metric => CheckMetrics(spec),
            SpecKind.Report => CheckReport(spec),
            _ => throw new ArgumentException("Only reports and metrics are in the catalogue.", nameof(spec)),
        };
        return checkedSpec with { CatalogueVersion = view.Snapshot.Version };
    }

    /// <param name="spec">The query.</param>
    /// <param name="period">Its days.</param>
    public void CheckSpan(QuerySpec spec, ResolvedTimeRange period)
    {
        var most = spec.Kind == SpecKind.Report
            ? view.Report(spec.ReportId!)?.MaxDateSpanDays ?? DefaultSpanDays
            : spec.Metrics.Select(id => view.Metric(id)?.MaxDateSpanDays ?? DefaultSpanDays).DefaultIfEmpty(DefaultSpanDays).Min();
        var days = period.To.DayNumber - period.From.DayNumber + 1;
        if (days > most)
        {
            throw new SpecException(
                SpecCodes.DateSpanExceeded, string.Create(CultureInfo.InvariantCulture, $"The period has {days} days; at most {most} are possible."), "/timeRange");
        }
    }

    /// <summary>The entries of a checked query. Null for a report that shows a view.</summary>
    public MetricQuery? Resolve(QuerySpec spec)
    {
        if (spec.Kind == SpecKind.Metric)
        {
            return new(
                [.. spec.Metrics.Select(id => view.Metric(id)!)], [.. spec.Dimensions.Select(id => view.Dimension(id)!)], spec.Filters, spec.TimeGrain,
                SortOf(spec), spec.Limit);
        }

        var report = view.Report(spec.ReportId!)!;
        var backing = report.Backing;
        if (backing.Kind == BackingKind.View)
        {
            return null;
        }

        // Entries of a report come from the file, not from the user, so they do not depend on the role.
        var content = view.Snapshot.Content;
        var limit = report.Parameters.FirstOrDefault(parameter => parameter.Role == ParameterRole.Limit) is { } parameter && spec.Params.TryGetValue(parameter.Name, out var text)
            ? int.Parse(text, CultureInfo.InvariantCulture)
            : backing.Limit;
        return new(
            [.. backing.Metrics.Select(id => content.Metrics[id])], [.. backing.DimensionsFor(view.Role).Select(id => content.Dimensions[id])],
            FiltersOf(spec), backing.TimeGrain, backing.Sort, limit);
    }

    /// <summary>The filters of a query; for a report, the fixed ones and its parameters.</summary>
    public IReadOnlyList<QueryFilter> FiltersOf(QuerySpec spec) => spec.Kind == SpecKind.Metric
        ? spec.Filters
        : [
            .. view.Report(spec.ReportId!)!.Backing.Filters,
            .. view.Report(spec.ReportId!)!.Parameters.Where(parameter => parameter.Filter is not null && spec.Params.ContainsKey(parameter.Name))
                .Select(parameter => new QueryFilter(parameter.Filter!, parameter.Op, parameter.ValuesOf(spec.Params[parameter.Name]))),
        ];

    /// <summary>The filters with typed values.</summary>
    public IReadOnlyList<PlannedFilter> Plan(IReadOnlyList<QueryFilter> filters) => [.. filters.Select((filter, i) =>
        filter.Dimension == FilterReader.Place
            ? FilterReader.ReadPlace(filter, view.Snapshot, At("/filters", i))
            : FilterReader.Read(filter, view.Snapshot.Content.Dimensions[filter.Dimension], At("/filters", i)))];

    private QuerySpec CheckMetrics(QuerySpec spec)
    {
        Require(spec.Metrics.Count is >= 1 and <= MaxMetrics, $"A query has 1 to {MaxMetrics} metrics.", "/metrics");
        Require(spec.Dimensions.Count <= MaxDimensions, $"A query has at most {MaxDimensions} dimensions.", "/dimensions");
        Require(spec.Filters.Count <= MaxFilters, $"A query has at most {MaxFilters} filters.", "/filters");
        Require(spec.Limit is null or (>= 1 and <= MaxRows), $"The limit must be from 1 to {MaxRows}.", "/limit");
        var metrics = spec.Metrics.Select((id, i) => view.Metric(id) ?? throw new SpecException(
            SpecCodes.UnknownMetric, "There is no such metric.", At("/metrics", i), CatalogueView.Closest(id, view.Metrics.Select(metric => metric.Id)))).ToList();
        CheckSameView(metrics);
        for (var i = 0; i < spec.Dimensions.Count; i++)
        {
            CheckDimension(spec.Dimensions[i], metrics, SpecCodes.UnknownDimension, At("/dimensions", i));
        }

        for (var i = 0; i < spec.Filters.Count; i++)
        {
            var path = At("/filters", i);
            if (spec.Filters[i].Dimension == FilterReader.Place)
            {
                CheckPlace(spec.Filters[i], metrics, path);
            }
            else
            {
                FilterReader.Read(spec.Filters[i], CheckDimension(spec.Filters[i].Dimension, metrics, SpecCodes.UnknownFilter, path + "/dimension"), path);
            }
        }

        CheckGrain(spec.TimeGrain, metrics);
        CheckSort(spec);
        if (spec.TimeRange is { } period)
        {
            CheckSpan(spec, period);
        }

        return spec with
        {
            Metrics = Sorted(spec.Metrics),
            Dimensions = Sorted(spec.Dimensions),
            Filters = [.. spec.Filters.Select(filter => FilterReader.Normalise(filter, view.Dimension(filter.Dimension)))
                .OrderBy(filter => filter.Dimension, StringComparer.Ordinal).ThenBy(filter => filter.Op)],
        };

        static IReadOnlyList<string> Sorted(IEnumerable<string> ids) => [.. ids.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
    }

    private QuerySpec CheckReport(QuerySpec spec)
    {
        var report = view.Report(spec.ReportId ?? "") ?? throw new SpecException(
            SpecCodes.UnknownReport, "There is no such report.", "/reportId", view.ClosestReports(spec.ReportId ?? ""));
        foreach (var name in spec.Params.Keys.Where(name => !report.Parameters.Any(parameter => parameter.Name == name)))
        {
            throw new SpecException(
                SpecCodes.UnknownParameter, $"The report has no parameter {name}.", "/parameters", [.. report.Parameters.Select(parameter => parameter.Name)]);
        }

        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var parameter in report.Parameters)
        {
            var value = spec.Params.GetValueOrDefault(parameter.Name) is { Length: > 0 } given ? given.Trim() : parameter.Default?.ToString();
            if (value is not null)
            {
                values[parameter.Name] = CheckParameter(parameter, value);
            }
            else if (parameter.Required)
            {
                throw new SpecException(SpecCodes.InvalidParameter, $"The parameter {parameter.Name} is required. Ask the user for it.", "/parameters/" + parameter.Name);
            }
        }

        var period = report.DefaultTimeRange is null ? null : spec.TimeRange;
        if (period is not null)
        {
            CheckSpan(spec, period);
        }

        return spec with { Params = values, TimeRange = period };
    }

    private string CheckParameter(ReportParameter parameter, string value)
    {
        var path = "/parameters/" + parameter.Name;
        switch (parameter.Type)
        {
            case ParameterType.Enum:
                return parameter.AllowedValues.FirstOrDefault(allowed => allowed.Synonyms.Prepend(allowed.Value).Contains(value, StringComparer.OrdinalIgnoreCase))?.Value
                    ?? throw new SpecException(
                        SpecCodes.InvalidParameter, $"{parameter.Name} has no such value.", path, [.. parameter.AllowedValues.Select(allowed => allowed.Value).Take(MaxOptions)]);
            case ParameterType.Int:
                return int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number >= (parameter.Min ?? 0) && number <= (parameter.Max ?? int.MaxValue)
                    ? number.ToString(CultureInfo.InvariantCulture)
                    : throw new SpecException(SpecCodes.InvalidParameter, $"{parameter.Name} must be a whole number from {parameter.Min ?? 0} to {parameter.Max ?? int.MaxValue}.", path);
            case ParameterType.Decimal:
                return decimal.TryParse(value, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var amount)
                    && amount >= (parameter.Min ?? decimal.MinValue) && amount <= (parameter.Max ?? decimal.MaxValue)
                    ? amount.ToString(CultureInfo.InvariantCulture)
                    : throw new SpecException(
                        SpecCodes.InvalidParameter,
                        string.Create(CultureInfo.InvariantCulture, $"{parameter.Name} must be a number from {parameter.Min ?? decimal.MinValue} to {parameter.Max ?? decimal.MaxValue}."),
                        path);
            default:
                Require(value.Length <= (parameter.MaxLength ?? 100), $"{parameter.Name} is too long.", path);
                var filter = new QueryFilter(parameter.Filter!, parameter.Op, parameter.ValuesOf(value));
                var dimension = view.Snapshot.Content.Dimensions[parameter.Filter!];
                FilterReader.Read(filter, dimension, path);
                return string.Join(", ", FilterReader.Normalise(filter, dimension).Values);
        }
    }

    /// <summary>Metrics of one query read the same view, so that the model asks one thing at a time (BR-CAT-E06-06).</summary>
    private static void CheckSameView(List<MetricEntry> metrics)
    {
        var groups = metrics.GroupBy(metric => metric.BaseView, StringComparer.OrdinalIgnoreCase).Select(group => string.Join(", ", group.Select(metric => metric.Id))).ToList();
        if (groups.Count > 1)
        {
            throw new SpecException(
                SpecCodes.IncompatibleMetrics, $"These metrics come from different data. Use one query for each group: {string.Join("; ", groups.Select(group => $"[{group}]"))}.",
                "/metrics", groups);
        }
    }

    private DimensionEntry CheckDimension(string id, List<MetricEntry> metrics, string unknownCode, string path)
    {
        var reachable = view.Dimensions.Where(dimension => metrics.TrueForAll(metric => view.Snapshot.Reaches(metric, dimension))).Select(dimension => dimension.Id);
        var dimension = view.Dimension(id) ?? throw new SpecException(unknownCode, "There is no such dimension.", path, CatalogueView.Closest(id, reachable));
        return metrics.Find(metric => !view.Snapshot.Reaches(metric, dimension)) is { } metric
            ? throw new SpecException(SpecCodes.IncompatibleDimension, $"{metric.Id} cannot be split or filtered by {id}.", path, CatalogueView.Closest(id, reachable))
            : dimension;
    }

    private void CheckPlace(QueryFilter filter, List<MetricEntry> metrics, string path)
    {
        var planned = FilterReader.ReadPlace(filter, view.Snapshot, path);
        if (metrics.Find(metric => !view.Snapshot.Reaches(metric, planned.Dimension)) is { } metric)
        {
            throw new SpecException(SpecCodes.IncompatibleDimension, $"{metric.Id} cannot be filtered by a place.", path);
        }
    }

    private void CheckGrain(TimeGrain grain, List<MetricEntry> metrics)
    {
        if (grain == TimeGrain.None)
        {
            return;
        }

        // For example growth against last month: its days are fixed, so there is none per week.
        var possible = metrics.SelectMany(metric => metric.Derived is { } derived
                ? derived.HasOwnPeriod ? [[]] : derived.Inputs.Select(input => GrainsOf(view.Snapshot.Content.Metrics[input.Metric]))
                : [GrainsOf(metric)])
            .Aggregate((a, b) => [.. a.Intersect(b)]);
        if (!possible.Contains(grain))
        {
            throw new SpecException(
                SpecCodes.InvalidTimeGrain, "These metrics cannot be shown by this time grain.", "/timeGrain",
                [.. possible.Select(TimeGrains.ColumnOf).OfType<string>().Prepend("none")]);
        }

        IReadOnlyList<TimeGrain> GrainsOf(MetricEntry metric) => view.Snapshot.Content.TimeDimensions[metric.TimeDimension].Grains;
    }

    private static void CheckSort(QuerySpec spec)
    {
        var fields = spec.Metrics.Concat(spec.Dimensions).Concat(TimeGrains.ColumnOf(spec.TimeGrain) is { } grain ? [grain] : []).ToList();
        for (var i = 0; i < spec.Sort.Count; i++)
        {
            if (!fields.Contains(spec.Sort[i].Field))
            {
                throw new SpecException(SpecCodes.InvalidParameter, "The order must be by a metric or dimension of the query.", At("/sort", i) + "/field", fields);
            }
        }
    }

    /// <summary>"Top 5" without an order means the highest values of the first metric.</summary>
    private static IReadOnlyList<QuerySort> SortOf(QuerySpec spec) => spec.Sort.Count == 0 && spec.Limit is not null
        ? [new(spec.Metrics[0], SortDirection.Descending)]
        : [.. spec.Sort.DistinctBy(sort => sort.Field)];

    private static void Require(bool condition, string message, string path)
    {
        if (!condition)
        {
            throw new SpecException(SpecCodes.InvalidParameter, message, path);
        }
    }

    private static string At(string path, int index) => string.Create(CultureInfo.InvariantCulture, $"{path}/{index}");
}
