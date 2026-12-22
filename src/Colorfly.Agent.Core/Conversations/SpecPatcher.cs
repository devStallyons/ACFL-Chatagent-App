using System.Text.RegularExpressions;
using Colorfly.Agent.Core.Runs;
using Colorfly.Agent.Core.Runs.Events;

namespace Colorfly.Agent.Core.Conversations;

/// <inheritdoc cref="ISpecPatcher"/>
/// <param name="catalogue">Null until E06 provides it; then nothing can be patched.</param>
public sealed partial class SpecPatcher(ISpecCatalogue? catalogue = null) : ISpecPatcher
{
    /// <summary>Changes in one patch; every filter and every parameter counts as one (BR-CONV-E04-10).</summary>
    public const int MaxChanges = 10;

    private const int MaxMetrics = 5;
    private const int MaxDimensions = 3;
    private const int MaxFilters = 10;
    private const int MaxFilterValues = 50;
    private const int MaxValueLength = 200;
    private const int MaxNameLength = 64;
    private const int MaxSort = 2;
    private const int MaxLimit = 5_000;

    public async Task<SpecPatchResult> ApplyAsync(
        TenantUserContext caller, LastQuerySpec? last, SpecPatch patch, ResolvedTimeRange? period, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(patch);
        if (patch.SetTimeRange is null != period is null)
        {
            throw new ArgumentException("The time range of the patch and its days belong together.", nameof(period));
        }

        if (last is null)
        {
            return SpecPatchResult.Failed(new(
                SpecErrorCodes.NoPreviousQuery, "This conversation has no previous query. Treat the question as a new one.", Path: null, []));
        }

        if (last.Spec.Kind == SpecKind.Sql)
        {
            return SpecPatchResult.Failed(new(
                SpecErrorCodes.NotForSql, "The previous query is generated SQL and cannot be refined. Write a new query.", Path: null, []));
        }

        if ((CheckForm(patch) ?? CheckKind(last.Spec, patch) ?? CheckPeriod(period)) is { } formError)
        {
            return SpecPatchResult.Failed(formError);
        }

        var (changed, error) = Change(last.Spec, patch, period);
        if (error is not null)
        {
            return SpecPatchResult.Failed(error);
        }

        var check = await (catalogue ?? throw new InvalidOperationException("No report catalogue is registered.")).CheckAsync(caller, changed, ct);
        if (check.Spec is not { } canonical)
        {
            return SpecPatchResult.Failed(check.Error ?? throw new InvalidOperationException("The report catalogue gave neither a query nor an error."));
        }

        if (canonical.Kind != last.Spec.Kind || canonical.Sql is not null)
        {
            throw new InvalidOperationException("A patch cannot change the kind of a query."); // BR-CONV-E04-11
        }

        canonical = canonical with { ResultHandle = null };
        return SpecPatchResult.Succeeded(new(canonical, patch, SpecDiff.Between(last.Spec, canonical)));
    }

    /// <summary>What can be wrong with a patch whatever query it changes.</summary>
    private static SpecError? CheckForm(SpecPatch patch)
    {
        var changes = (patch.RemoveFilters?.Count ?? 0) + (patch.AddFilters?.Count ?? 0) + (patch.SetParameters?.Count ?? 0)
            + CountOf(patch.SetTimeRange) + CountOf(patch.SetDimensions) + CountOf(patch.SetTimeGrain) + CountOf(patch.SetMetrics)
            + CountOf(patch.SetSort) + CountOf(patch.SetLimit);
        if (changes is 0 or > MaxChanges)
        {
            return Invalid(path: null, $"A patch needs 1 to {MaxChanges} changes; every filter and every parameter counts as one.");
        }

        return CheckIds(patch.RemoveFilters, "/removeFilters", 0, MaxFilters)
            ?? CheckIds(patch.SetDimensions, "/setDimensions", 0, MaxDimensions)
            ?? CheckIds(patch.SetMetrics, "/setMetrics", 1, MaxMetrics)
            ?? CheckEach(patch.AddFilters, "/addFilters", CheckFilter)
            ?? CheckEach(patch.SetParameters, "/setParameters", CheckParameter)
            ?? CheckSort(patch.SetSort)
            ?? (patch.SetTimeGrain is { } grain && !Enum.IsDefined(grain) ? Invalid("/setTimeGrain", "Unknown time grain.") : null)
            ?? (patch.SetLimit is < 1 or > MaxLimit ? Invalid("/setLimit", $"The limit must be from 1 to {MaxLimit}.") : null);

        static int CountOf(object? field) => field is null ? 0 : 1;
    }

    /// <summary>A report has parameters and a period, everything else belongs to metrics (E05 §5.1.2, §5.1.3).</summary>
    private static SpecError? CheckKind(QuerySpec spec, SpecPatch patch)
    {
        if (spec.Kind == SpecKind.Metric)
        {
            return patch.SetParameters is null ? null : Invalid("/setParameters", "Only a report has parameters. Use filters for a metric.");
        }

        var path = patch switch
        {
            { RemoveFilters: not null } => "/removeFilters",
            { AddFilters: not null } => "/addFilters",
            { SetDimensions: not null } => "/setDimensions",
            { SetTimeGrain: not null } => "/setTimeGrain",
            { SetMetrics: not null } => "/setMetrics",
            { SetSort: not null } => "/setSort",
            { SetLimit: not null } => "/setLimit",
            _ => null,
        };
        return path is null ? null : Invalid(path, "The previous query is a report: only its parameters and time range can change.", "setParameters", "setTimeRange");
    }

    private static SpecError? CheckPeriod(ResolvedTimeRange? period) =>
        period is not null && period.From > period.To ? Invalid("/setTimeRange", "The first day is after the last day.") : null;

    private static (QuerySpec Spec, SpecError? Error) Change(QuerySpec spec, SpecPatch patch, ResolvedTimeRange? period)
    {
        // Removing comes first, so that one patch can replace a filter.
        var filters = spec.Filters.ToList();
        foreach (var (dimension, i) in (patch.RemoveFilters ?? []).Select((d, i) => (d, i)))
        {
            if (filters.RemoveAll(f => f.Dimension == dimension) == 0)
            {
                return (spec, Invalid($"/removeFilters/{i}", "The previous query has no filter on this dimension.", [.. spec.Filters.Select(f => f.Dimension).Distinct()]));
            }
        }

        foreach (var (filter, i) in (patch.AddFilters ?? []).Select((f, i) => (f, i)))
        {
            // Both filters together would usually find nothing, so the model has to say what it wants.
            if (filters.Exists(f => f.Dimension == filter.Dimension))
            {
                return (spec, Invalid($"/addFilters/{i}/dimension", "This dimension already has a filter. To replace it, also name the dimension in removeFilters."));
            }

            filters.Add(filter);
        }

        if (filters.Count > MaxFilters)
        {
            return (spec, Invalid("/addFilters", $"A query has at most {MaxFilters} filters."));
        }

        var parameters = new Dictionary<string, string>(spec.Params, StringComparer.Ordinal);
        foreach (var parameter in patch.SetParameters ?? [])
        {
            parameters[parameter.Name] = parameter.Value;
        }

        var metrics = patch.SetMetrics ?? spec.Metrics;
        var dimensions = patch.SetDimensions ?? spec.Dimensions;

        // An old order by a column that the patch takes away goes with it.
        var gone = spec.Metrics.Except(metrics).Concat(spec.Dimensions.Except(dimensions)).ToHashSet(StringComparer.Ordinal);
        return (spec with
        {
            Params = parameters,
            Metrics = metrics,
            Dimensions = dimensions,
            Filters = filters,
            TimeRange = period ?? spec.TimeRange,
            TimeGrain = patch.SetTimeGrain ?? spec.TimeGrain,
            Sort = patch.SetSort ?? [.. spec.Sort.Where(s => !gone.Contains(s.Field))],
            Limit = patch.SetLimit ?? spec.Limit,
            KpiDefault = patch.SetMetrics is null ? spec.KpiDefault : null, // the metric has now been named
            ResultHandle = null,
        }, null);
    }

    private static SpecError? CheckIds(IReadOnlyList<string>? ids, string path, int min, int max)
    {
        if (ids is null)
        {
            return null;
        }

        if (ids.Count < min || ids.Count > max)
        {
            return Invalid(path, $"Needs {min} to {max} ids.");
        }

        for (var i = 0; i < ids.Count; i++)
        {
            if (!IsId(ids[i]))
            {
                return Invalid($"{path}/{i}", "Not a valid id.");
            }
        }

        return ids.Distinct(StringComparer.Ordinal).Count() == ids.Count ? null : Invalid(path, "An id appears twice.");
    }

    private static SpecError? CheckEach<T>(IReadOnlyList<T>? items, string path, Func<T, string, SpecError?> check)
    {
        for (var i = 0; i < items?.Count; i++)
        {
            if ((items[i] is null ? Invalid($"{path}/{i}", "Must not be null.") : check(items[i], $"{path}/{i}")) is { } error)
            {
                return error;
            }
        }

        return null;
    }

    private static SpecError? CheckFilter(QueryFilter filter, string path)
    {
        if (!IsId(filter.Dimension))
        {
            return Invalid(path + "/dimension", "Not a valid id.");
        }

        var (min, max) = filter.Op switch
        {
            QueryOperator.In or QueryOperator.NotIn => (1, MaxFilterValues),
            QueryOperator.Between => (2, 2),
            QueryOperator.Equal or QueryOperator.NotEqual or QueryOperator.AtLeast or QueryOperator.AtMost or QueryOperator.Contains => (1, 1),
            _ => (0, 0),
        };
        if (max == 0)
        {
            return Invalid(path + "/op", "Unknown operator.");
        }

        if (filter.Values is null || filter.Values.Count < min || filter.Values.Count > max)
        {
            return Invalid(path + "/values", min == max ? $"This operator needs {min} value(s)." : $"This operator needs {min} to {max} values.");
        }

        return filter.Values.All(v => v is { Length: > 0 and <= MaxValueLength })
            ? null
            : Invalid(path + "/values", $"A value needs 1 to {MaxValueLength} characters.");
    }

    private static SpecError? CheckParameter(SpecParameter parameter, string path) =>
        parameter.Name is not { Length: > 0 and <= MaxNameLength } ? Invalid(path + "/name", $"A name needs 1 to {MaxNameLength} characters.")
        : parameter.Value is not { Length: <= MaxValueLength } ? Invalid(path + "/value", $"A value has at most {MaxValueLength} characters.")
        : null;

    private static SpecError? CheckSort(IReadOnlyList<QuerySort>? sort) =>
        sort?.Count > MaxSort
            ? Invalid("/setSort", $"At most {MaxSort} fields.")
            : CheckEach(sort, "/setSort", static (item, path) =>
                !IsId(item.Field) ? Invalid(path + "/field", "Not a valid id.")
                : !Enum.IsDefined(item.Direction) ? Invalid(path + "/direction", "Unknown direction.")
                : null);

    private static bool IsId(string? value) => value is not null && IdPattern().IsMatch(value);

    private static SpecError Invalid(string? path, string message, params string[] validOptions) =>
        new(SpecErrorCodes.PatchInvalid, message, path, validOptions);

    [GeneratedRegex(@"^[a-z][a-z0-9_]{1,63}\z", RegexOptions.CultureInvariant)]
    private static partial Regex IdPattern();
}
