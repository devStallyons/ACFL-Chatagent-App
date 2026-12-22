using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Colorfly.Agent.Catalogue.Compile;
using Colorfly.Agent.Catalogue.Model;
using Colorfly.Agent.Core.Conversations;
using Colorfly.Agent.Core.Queries;
using Colorfly.Agent.Core.Runs;

namespace Colorfly.Agent.Catalogue.Loading;

/// <summary>The rules that need more than one file (E06 §3.3 steps 2 and 2b). Reports are in the other part.</summary>
/// <param name="content">The files.</param>
/// <param name="options">Where the catalogue is going to run.</param>
/// <param name="findings">Takes the problems.</param>
internal sealed partial class CatalogueRules(CatalogueContent content, CatalogueLoadOptions options, List<Finding> findings)
{
    private const int MinHinglish = 3;
    private static readonly TimeSpan PatternTimeout = TimeSpan.FromMilliseconds(250);

    /// <summary>Values of the catalogue as its files write them.</summary>
    private static readonly JsonSerializerOptions EnumNames = new() { Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) } };

    private readonly JoinGraph graph = new(content.Joins);

    public void Check()
    {
        CheckObjects();
        CheckJoins();
        CheckIntents();
        CheckTimes();
        foreach (var dimension in content.Dimensions.Values)
        {
            CheckEntry(dimension, searchable: false);
            CheckDimension(dimension);
        }

        foreach (var metric in content.Metrics.Values)
        {
            CheckEntry(metric, searchable: true);
            CheckKpi(metric.Id, metric.Kpi);
            CheckMetric(metric);
        }

        foreach (var report in content.Reports.Values)
        {
            CheckEntry(report, searchable: true);
            CheckKpi(report.Id, report.Kpi);
            CheckReport(report);
            if (content.Metrics.ContainsKey(report.Id))
            {
                Error(report.Id, "id", "is also the id of a metric");
            }
        }

        CheckSynonyms();
        CheckExcluded();
    }

    private void CheckObjects()
    {
        foreach (var item in content.Objects.Values)
        {
            if (item is { ReadOnlyReviewed: true, DevelopmentPlaceholder: false, ReviewedBy: not null, ReviewedOn: not null })
            {
                continue;
            }

            if (item is { DevelopmentPlaceholder: true, ReadOnlyReviewed: false } && options.AcceptPlaceholders)
            {
                Warn("reviewed-objects.yaml", item.Name, "has not been reviewed by a DBA; only a development environment accepts that");
            }
            else
            {
                Error("reviewed-objects.yaml", item.Name, "needs a review by a DBA: readOnlyReviewed, reviewedBy and reviewedOn");
            }
        }
    }

    private void CheckJoins()
    {
        for (var i = 0; i < content.Joins.Count; i++)
        {
            var (join, path) = (content.Joins[i], Indexed("joins", i));
            CheckColumns("joins.yaml", path, join.From, join.On.Select(key => key.Left));
            CheckColumns("joins.yaml", path, join.To, join.On.Select(key => key.Right));
            var keys = join.On.Select(key => key.Right).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (content.Objects.TryGetValue(join.To, out var target) && !target.UniqueKeys.Any(keys.SetEquals))
            {
                Error("joins.yaml", path, $"{string.Join(", ", keys)} is not a unique key of {join.To}, so rows could be counted twice");
            }
        }

        if (graph.FindCycle() is { } view)
        {
            Error("joins.yaml", "", $"the joins form a circle at {view}");
        }
    }

    private void CheckIntents()
    {
        foreach (var (role, kpis) in content.Intents.RoleDefaults)
        {
            CheckRole("intent-map.yaml", $"roleDefaults.{role}", role);
            foreach (var kpi in kpis.Where(kpi => !content.Intents.Kpis.ContainsKey(kpi)))
            {
                Error("intent-map.yaml", $"roleDefaults.{role}", $"{kpi} is not a KPI of this file");
            }
        }
    }

    private void CheckTimes()
    {
        foreach (var time in content.TimeDimensions.Values)
        {
            CheckColumns(time.Id, "column", time.View, time.SnapshotKey is { } key ? [time.Column, key] : [time.Column]);
            if (time.SnapshotKey is not null && time.Mode != TimeMode.Snapshot)
            {
                Error(time.Id, "snapshotKey", "only goes with the mode snapshot");
            }

            if (time.Mode == TimeMode.Snapshot && time.Grains.Count > 0)
            {
                Error(time.Id, "grains", "a snapshot cannot be added up over days");
            }

            if (time.Mode == TimeMode.MonthText && time.Grains.Any(grain => grain is TimeGrain.Day or TimeGrain.Week))
            {
                Error(time.Id, "grains", "a month has no days or weeks");
            }
        }
    }

    private void CheckEntry(CatalogueEntry entry, bool searchable)
    {
        if (entry.Status == EntryStatus.Deprecated)
        {
            var known = entry switch
            {
                ReportEntry => content.Reports.ContainsKey(entry.ReplacedBy ?? ""),
                MetricEntry => content.Metrics.ContainsKey(entry.ReplacedBy ?? ""),
                _ => content.Dimensions.ContainsKey(entry.ReplacedBy ?? ""),
            };
            if (!known)
            {
                Error(entry.Id, "replacedBy", "must be the id of the entry to use instead");
            }
        }
        else if (searchable && (entry.Synonyms.Hinglish.Count < MinHinglish || entry.Synonyms.Hi.Count == 0))
        {
            Error(entry.Id, "synonyms", $"an active entry needs at least {MinHinglish} Hinglish and 1 Hindi synonym");
        }
    }

    private void CheckKpi(string id, string? kpi)
    {
        if (kpi is not null && !content.Intents.Kpis.ContainsKey(kpi))
        {
            Error(id, "kpi", $"{kpi} is not a KPI of intent-map.yaml");
        }
    }

    private void CheckDimension(DimensionEntry dimension)
    {
        CheckColumns(dimension.Id, "column", dimension.View, [dimension.Column], dimension.SqlType);
        for (var i = 0; i < dimension.AlsoOn.Count; i++)
        {
            CheckColumns(dimension.Id, Indexed("alsoOn", i), dimension.AlsoOn[i].View, [dimension.AlsoOn[i].Column], dimension.SqlType);
        }

        if (dimension.VoiceHint && dimension.Pii != Pii.None)
        {
            Error(dimension.Id, "voiceHint", "vocabulary hints are never personal data (BR-VOX-E12-10): voiceHint needs pii: none");
        }

        if (dimension.Bands.Count == 0)
        {
            return;
        }

        var limits = dimension.Bands.SkipLast(1).Select(band => band.Below ?? int.MinValue).ToList();
        if (dimension.Bands[^1].Below is not null || limits.Contains(int.MinValue) || !limits.SequenceEqual(limits.Distinct().Order()))
        {
            Error(dimension.Id, "bands", "every band but the last needs below, in rising order");
        }

        if (dimension.FilterOps.Any(op => op is not (QueryOperator.Equal or QueryOperator.In or QueryOperator.NotEqual or QueryOperator.NotIn)))
        {
            Error(dimension.Id, "filterOps", "bands can only be compared with eq, ne, in and not_in");
        }
    }

    private void CheckMetric(MetricEntry metric)
    {
        CheckScope(metric.Id, metric.ScopeColumn, metric.BaseView);
        if (!content.TimeDimensions.TryGetValue(metric.TimeDimension, out var time))
        {
            Error(metric.Id, "timeDimension", $"{metric.TimeDimension} does not exist");
        }
        else if (!Same(time.View, metric.BaseView))
        {
            Error(metric.Id, "timeDimension", $"{metric.TimeDimension} is a column of {time.View}, not of {metric.BaseView}");
        }

        foreach (var filter in metric.AllowedFilters ?? [])
        {
            if (!content.Dimensions.TryGetValue(filter, out var dimension))
            {
                Error(metric.Id, "allowedFilters", $"the dimension {filter} does not exist");
            }
            else if (graph.PathTo(dimension, metric.BaseView) is null)
            {
                Error(metric.Id, "allowedFilters", $"the dimension {filter} cannot be reached from {metric.BaseView}");
            }
        }

        switch (metric)
        {
            case { Expression: { } expression, Derived: null }:
                CheckExpression(metric, expression);
                break;
            case { Expression: null, Derived: { } derived }:
                CheckDerived(metric, derived);
                break;
            default:
                Error(metric.Id, "expression", "a metric has either expression or derived");
                break;
        }
    }

    private void CheckExpression(MetricEntry metric, MetricExpression expression)
    {
        if (expression.Column == "*" && expression.Aggregate != Aggregate.Count)
        {
            Error(metric.Id, "expression.column", "* only goes with count");
        }

        var columns = expression.Where.Select(condition => condition.Column);
        CheckColumns(metric.Id, "expression", metric.BaseView, expression.Column == "*" ? columns : columns.Prepend(expression.Column));
        if (metric.ZeroBaseReason is not null)
        {
            Error(metric.Id, "zeroBaseReason", "a metric with an expression has no base");
        }
    }

    private void CheckDerived(MetricEntry metric, DerivedMetric derived)
    {
        for (var i = 0; i < derived.Inputs.Count; i++)
        {
            var input = content.Metrics.GetValueOrDefault(derived.Inputs[i].Metric);
            if (input?.Expression is null)
            {
                Error(metric.Id, Indexed("derived.inputs", i), $"{derived.Inputs[i].Metric} is not a metric with an expression");
            }
            else if (!Same(input.BaseView, metric.BaseView) && !metric.AcrossViews)
            {
                Error(metric.Id, "acrossViews", $"must be true: {input.Id} reads {input.BaseView}");
            }
        }

        var (least, most) = derived.Op switch
        {
            DerivedOp.SumSigned => (2, 4),
            DerivedOp.Ratio or DerivedOp.Difference or DerivedOp.StockCover or DerivedOp.RunRate => (2, 2),
            _ => (1, 1),
        };
        if (derived.Inputs.Count < least || derived.Inputs.Count > most)
        {
            Error(metric.Id, "derived.inputs", "has the wrong number of metrics for the operation");
        }

        if (derived.Op == DerivedOp.PeriodGrowth != derived.CompareTo is not null)
        {
            Error(metric.Id, "derived.compareTo", "goes with period_growth, and only with it");
        }

        // Only a day per row can be moved by a month or divided by the days that have passed.
        // A run rate counts the days of its sales, the first input; the target is one of the whole month.
        var last = content.Metrics.GetValueOrDefault(derived.Inputs[derived.Op == DerivedOp.RunRate ? 0 : ^1].Metric);
        if (derived.HasOwnPeriod && last is not null && content.TimeDimensions.GetValueOrDefault(last.TimeDimension)?.Mode != TimeMode.Range)
        {
            Error(metric.Id, "derived.inputs", $"{last.Id} has no row per day");
        }

        if (derived.HasBase != metric.ZeroBaseReason is not null)
        {
            Error(metric.Id, "zeroBaseReason", "goes with an operation that divides, and only with it");
        }

        CheckScale(metric, derived);
    }

    /// <summary>
    /// The compiler does not scale the inputs, so they need one scale; a sum, a difference, a projection or a run rate keeps
    /// it, and the result shaper multiplies by the scale of the metric (E06 unitScale). A ratio, a growth, a share and a cover
    /// have a scale of their own.
    /// </summary>
    private void CheckScale(MetricEntry metric, DerivedMetric derived)
    {
        var inputs = derived.Inputs.Select(input => content.Metrics.GetValueOrDefault(input.Metric)).OfType<MetricEntry>().ToList();
        if (inputs.Count == 0)
        {
            return;
        }

        // Rupees and units are both stored as they are, so their ratio is a price per unit (activation_asp).
        var pricePerUnit = derived.Op == DerivedOp.Ratio && inputs is [{ UnitScale: UnitScale.Inr }, { UnitScale: UnitScale.Units }];
        if (inputs.DistinctBy(input => input.UnitScale).Count() > 1 && !pricePerUnit)
        {
            Error(metric.Id, "derived.inputs", $"must have one unitScale: {string.Join(", ", inputs.Select(input => $"{input.Id} is {NameOf(input.UnitScale)}"))}");
        }
        else if (derived.Op is DerivedOp.Difference or DerivedOp.SumSigned or DerivedOp.Projection or DerivedOp.RunRate
                 && metric.UnitScale != inputs[0].UnitScale)
        {
            Error(metric.Id, "unitScale", $"must be {NameOf(inputs[0].UnitScale)}, the scale of its inputs");
        }
    }

    private void CheckScope(string id, ScopeRule scope, string view)
    {
        if (scope.Mode == ScopeMode.Unscoped)
        {
            if (scope.KeyType != ScopeKeyType.None || scope.Column is not null || options.Views?.Find(view) is { ScopeNeutral: false })
            {
                Error(id, "scopeColumn", "only reference data without rows of a dealer can be unscoped");
            }
        }
        else if (scope.Column is null || scope.KeyType == ScopeKeyType.None)
        {
            Error(id, "scopeColumn", "needs a column and a key type");
        }
        else
        {
            CheckColumns(id, "scopeColumn", view, [scope.Column]);

            // The scope column of the view holds the codes of its key, for example the dealers for accessories (E09). Another
            // column may hold others: the MDD accounts of a row of a dealer.
            if (options.Views?.Find(view) is { Scope: [var declared, ..] } && Same(declared.Column, scope.Column)
                && SourceWriter.KeyTypeOf(declared.Key) != scope.KeyType)
            {
                Error(
                    id, "scopeColumn", $"{declared.Column} of {view} has the scope key {NameOf(SourceWriter.KeyTypeOf(declared.Key))} in schema/ai-views.yaml, not {NameOf(scope.KeyType)}");
            }
        }
    }

    /// <summary>The view must be reviewed, and the columns must be those of <c>schema/ai-views.yaml</c>.</summary>
    private void CheckColumns(string id, string path, string view, IEnumerable<string> columns, string? sqlType = null)
    {
        if (!content.Objects.ContainsKey(view))
        {
            Error(id, path, $"{view} is not in reviewed-objects.yaml");
        }

        if (options.Views is not { } views)
        {
            return;
        }

        if (views.Find(view) is not { } known)
        {
            Error(id, path, $"{view} is not in schema/ai-views.yaml");
            return;
        }

        foreach (var column in columns)
        {
            var declared = known.Columns.FirstOrDefault(item => Same(item.Name, column));
            if (declared is null)
            {
                Error(id, path, $"{view} has no column {column}");
            }
            else if (sqlType is not null && !SqlType.Parse(sqlType).FitsWith(SqlType.Parse(declared.SqlType)))
            {
                Error(id, path, $"{column} is {declared.SqlType}, not {sqlType}");
            }
        }
    }

    private void CheckSynonyms()
    {
        var entries = content.Reports.Values.Concat<CatalogueEntry>(content.Metrics.Values).Where(entry => entry.Status == EntryStatus.Active);
        var shared = entries.SelectMany(entry => entry.Synonyms.All.Select(word => (Word: word.ToLowerInvariant(), entry.Id))).Distinct()
            .GroupBy(pair => pair.Word, pair => pair.Id).Where(group => group.Count() > 1);
        foreach (var group in shared)
        {
            var ids = group.Order(StringComparer.Ordinal).ToList();
            Warn(ids[0], "synonyms", $"'{group.Key}' is also used by {string.Join(", ", ids.Skip(1))}");
        }
    }

    /// <summary>Nothing about staff, salaries and so on in this release (BR-CAT-E06-18).</summary>
    private void CheckExcluded()
    {
        var entries = content.Reports.Values.Select(report => ((CatalogueEntry)report, report.Backing.Object ?? ""))
            .Concat(content.Metrics.Values.Select(metric => ((CatalogueEntry)metric, metric.BaseView)))
            .Concat(content.Dimensions.Values.Select(dimension => ((CatalogueEntry)dimension, $"{dimension.View}.{dimension.Column}")));
        foreach (var (entry, source) in entries)
        {
            var texts = new[] { entry.Id, entry.Title.En, source };
            if (content.ExcludedAreas.FirstOrDefault(area => area.Patterns.Any(pattern => Array.Exists(texts, text => Matches(text, pattern)))) is { } hit)
            {
                Error(entry.Id, "", $"belongs to the area {hit.Id}, which this release must not answer");
            }
        }

        static bool Matches(string text, string pattern) =>
            Regex.IsMatch(text, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, PatternTimeout);
    }

    private void CheckRole(string id, string path, string role)
    {
        if (!PortalRoles.All.Contains(role))
        {
            Error(id, path, $"{role} is not a portal role");
        }
    }

    private static string NameOf<T>(T value)
        where T : struct, Enum => JsonSerializer.Serialize(value, EnumNames).Trim('"');

    private static string Indexed(string field, int index) => string.Create(CultureInfo.InvariantCulture, $"{field}[{index}]");

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private void Error(string entry, string path, string message) => findings.Add(new(FindingLevel.Error, entry, path, message));

    private void Warn(string entry, string path, string message) => findings.Add(new(FindingLevel.Warning, entry, path, message));
}
