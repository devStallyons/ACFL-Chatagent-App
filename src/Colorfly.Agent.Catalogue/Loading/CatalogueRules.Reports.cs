using Colorfly.Agent.Catalogue.Compile;
using Colorfly.Agent.Catalogue.Model;
using Colorfly.Agent.Catalogue.Specs;

namespace Colorfly.Agent.Catalogue.Loading;

/// <content>The rules for reports.</content>
internal sealed partial class CatalogueRules
{
    private void CheckReport(ReportEntry report)
    {
        foreach (var role in report.Backing.DimensionByRole.Keys)
        {
            CheckRole(report.Id, "backing.dimensionByRole", role);
        }

        foreach (var parameter in report.Parameters)
        {
            CheckParameter(report, parameter);
        }

        if (report.Backing.Kind == BackingKind.View)
        {
            CheckViewReport(report);
        }
        else
        {
            CheckMetricReport(report);
        }
    }

    private void CheckParameter(ReportEntry report, ReportParameter parameter)
    {
        var path = $"parameters.{parameter.Name}";
        if (parameter.Role == ParameterRole.Limit ? parameter.Type != ParameterType.Int || parameter.Max is null : parameter.Filter is null)
        {
            Error(report.Id, path, "a filter names its dimension; a limit is an int with max");
        }

        if (parameter.Type == ParameterType.Enum != parameter.AllowedValues.Count > 0)
        {
            Error(report.Id, path, "allowedValues goes with enum, and only with it");
        }

        if (parameter.Filter is { } id && content.Dimensions.TryGetValue(id, out var dimension) && !dimension.FilterOps.Contains(parameter.Op))
        {
            Error(report.Id, path, $"{id} cannot be filtered with {FilterReader.WireName(parameter.Op)}");
        }
    }

    private void CheckViewReport(ReportEntry report)
    {
        var backing = report.Backing;
        if (backing.Object is null || report.Output.Count == 0 || backing.DefaultOrder.Count == 0 || backing.Metrics.Count > 0
            || report.DefaultTimeRange is not null)
        {
            Error(report.Id, "backing", "a view report needs object, defaultOrder and output, and has neither metrics nor a period");
            return;
        }

        CheckScope(report.Id, report.ScopeColumn, backing.Object);
        if (backing.Count is { } count && !report.Output.Any(column => column.Name == count && column.Type == FieldType.Int))
        {
            Error(report.Id, "backing.count", $"{count} is not an int column of output");
            return;
        }

        CheckColumns(report.Id, "output", backing.Object, report.Output.Select(column => column.Name).Where(backing.IsViewColumn));
        CheckColumns(report.Id, "backing.defaultOrder", backing.Object, backing.DefaultOrder.Select(order => order.Column).Where(backing.IsViewColumn));
        foreach (var id in FiltersOf(report))
        {
            if (!content.Dimensions.TryGetValue(id, out var dimension))
            {
                Error(report.Id, "parameters", $"the dimension {id} does not exist");
            }
            else if (graph.PathTo(dimension, backing.Object) is null)
            {
                Error(report.Id, "parameters", $"the dimension {id} cannot be reached from {backing.Object}");
            }
        }
    }

    private void CheckMetricReport(ReportEntry report)
    {
        var backing = report.Backing;
        if (backing.Metrics.Count == 0 || backing.Object is not null || report.Output.Count > 0 || report.DefaultTimeRange is null)
        {
            Error(report.Id, "backing", "a metric report needs metrics and defaultTimeRange, and has neither object nor output");
            return;
        }

        var inputs = new HashSet<MetricEntry>();
        foreach (var id in backing.Metrics)
        {
            if (!content.Metrics.TryGetValue(id, out var metric))
            {
                Error(report.Id, "backing.metrics", $"the metric {id} does not exist");
                continue;
            }

            if (report.AllowedRoles.Except(metric.AllowedRoles).FirstOrDefault() is { } role)
            {
                Error(report.Id, "allowedRoles", $"{role} may not use the metric {id}");
            }

            inputs.UnionWith(metric.Expression is null
                ? metric.Derived!.Inputs.Select(input => content.Metrics.GetValueOrDefault(input.Metric)).OfType<MetricEntry>()
                : [metric]);
        }

        foreach (var id in backing.Dimensions.Concat(backing.DimensionByRole.Values).Concat(FiltersOf(report)).Distinct(StringComparer.Ordinal))
        {
            if (!content.Dimensions.TryGetValue(id, out var dimension))
            {
                Error(report.Id, "backing", $"the dimension {id} does not exist");
            }
            else if (inputs.FirstOrDefault(input => !CanUse(input, dimension)) is { } input)
            {
                Error(report.Id, "backing", $"the dimension {id} cannot be used with {input.Id}");
            }
        }

        foreach (var sort in backing.Sort.Where(sort =>
            !backing.Metrics.Contains(sort.Field) && !backing.Dimensions.Contains(sort.Field) && sort.Field != TimeGrains.ColumnOf(backing.TimeGrain)))
        {
            Error(report.Id, "backing.sort", $"{sort.Field} is not a column of the report");
        }
    }

    private bool CanUse(MetricEntry metric, DimensionEntry dimension) =>
        (metric.AllowedFilters?.Contains(dimension.Id) ?? true) && graph.PathTo(dimension, metric.BaseView) is not null;

    private static IEnumerable<string> FiltersOf(ReportEntry report) =>
        report.Parameters.Select(parameter => parameter.Filter).OfType<string>().Concat(report.Backing.Filters.Select(filter => filter.Dimension));
}
