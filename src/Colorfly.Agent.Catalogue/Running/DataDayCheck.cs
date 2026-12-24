using System.Data;
using Colorfly.Agent.Catalogue.Model;
using Colorfly.Agent.Core.Language;
using Colorfly.Agent.Core.Queries;
using Colorfly.Agent.Core.Runs;
using Colorfly.Agent.Core.Tenancy;
using Microsoft.Extensions.Logging;

namespace Colorfly.Agent.Catalogue.Running;

/// <summary>
/// Checks the newest day of the daily datasets in their own view when the date column of that view is text. In most
/// client databases the dates of the dumps are nvarchar in several formats, and <c>ai.data_freshness</c> takes MAX() of
/// that text: it said 09-Sep-2026 while the data ran to 15-Dec-2026 (RKA_DB live, 2026-12-21), so the agent called
/// loaded months "not loaded". The check reads the days the way the queries read them, once per tenant every 30 minutes,
/// and a later day than that of the view wins. A date column is never checked: its MAX() is right.
/// Until a check has finished, the day of a checked dataset is unknown rather than that of the view: on a slow remote
/// database the first check took longer than a run waits, and the answers called loaded months "not loaded" (RKA_DB live,
/// 2026-12-24). Later runs take the days of the last finished check while the next one runs or after it fails.
/// </summary>
internal sealed partial class DataDayCheck(ITenantQueryExecutor executor, ICatalogue catalogue, TimeProvider time, ILogger<DataDayCheck> logger)
{
    /// <summary>How long the days of a check stand. Data is loaded once a day.</summary>
    public static readonly TimeSpan CheckAge = TimeSpan.FromMinutes(30);

    /// <summary>When a check that failed is tried again: a remote database under load can take more than 30 s for it.</summary>
    public static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(5);

    /// <summary>How long a run waits for a check that is still going; later runs take its days.</summary>
    public static readonly TimeSpan RunWait = TimeSpan.FromSeconds(10);

    /// <summary>The check reads a whole view: on a remote database that takes more than the 5 s of a lookup.</summary>
    public static readonly TimeSpan QueryLimit = TimeSpan.FromSeconds(30);

    private static readonly string[] DateTypes = ["date", "datetime", "datetime2", "smalldatetime", "datetimeoffset"];

    private readonly Dictionary<string, Check> checks = new(StringComparer.Ordinal);

    /// <param name="run">The run whose read of <c>ai.data_freshness</c> gave <paramref name="dates"/>.</param>
    /// <param name="dates">The days of the view, by dataset.</param>
    /// <param name="ct">Cancels the wait of the run, not the check.</param>
    /// <returns>The days, with those of the check where they are later.</returns>
    public async Task<Dictionary<string, DateOnly?>> ApplyAsync(RunContext run, Dictionary<string, DateOnly?> dates, CancellationToken ct)
    {
        var sources = SourcesOf(catalogue.For(run).Content, dates);
        if (sources.Count == 0)
        {
            return dates;
        }

        Check? check;
        var now = time.GetUtcNow();
        lock (checks)
        {
            var key = $"{run.Caller.Tenant.TenantId:N}/{run.Caller.Tenant.RegistryGeneration}";
            if (!checks.TryGetValue(key, out check) || now - check.StartedAt >= (check.Days.IsFaulted ? RetryAfter : CheckAge))
            {
                // The view can stay on its wrong day for months: a new check only reads the days after those found before.
                var earlier = check?.Days is { IsCompletedSuccessfully: true } done ? done.Result : check?.Earlier;
                var tenant = run.Caller.Tenant.Identifier;
                check = new(now, Task.Run(() => CheckAsync(run, sources, dates, earlier ?? []), CancellationToken.None), earlier);
                _ = check.Days.ContinueWith(
                    failed => LogFailed(failed.Exception!.GetBaseException(), tenant),
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
                checks[key] = check;
            }
        }

        Dictionary<string, DateOnly>? days;
        try
        {
            days = await check.Days.WaitAsync(RunWait, time, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            days = check.Earlier; // the check goes on, or is tried again, for the next run; a failure is logged once
        }

        var merged = new Dictionary<string, DateOnly?>(dates, StringComparer.Ordinal);
        if (days is null)
        {
            // MAX() of text dates can be months off. A missing dataset is an unknown day: the answer says it cannot tell how
            // new the data is. A null day would mean "never loaded", and the answer would call the period "not loaded".
            foreach (var measure in sources.SelectMany(source => source.Measures))
            {
                merged.Remove(measure.Dataset);
            }

            return merged;
        }

        foreach (var (dataset, day) in days)
        {
            if (merged.GetValueOrDefault(dataset) is { } before && day > before)
            {
                merged[dataset] = day;
            }
        }

        return merged;
    }

    /// <summary>Per view and date column: the datasets with a day in the view, each with a column that it adds up.</summary>
    private static List<Source> SourcesOf(CatalogueContent content, IReadOnlyDictionary<string, DateOnly?> dates) =>
    [
        .. content.Metrics.Values
            .Where(metric => metric is { Derived: null, Expression: { Aggregate: Aggregate.Sum, Where.Count: 0 }, FreshnessDataset.Count: 1 }
                && metric.Expression.Column != "*"
                && dates.GetValueOrDefault(metric.FreshnessDataset[0]) is not null
                && content.TimeDimensions.TryGetValue(metric.TimeDimension, out var days)
                && days.Mode == TimeMode.Range
                && string.Equals(days.View, metric.BaseView, StringComparison.OrdinalIgnoreCase))
            .GroupBy(metric => metric.FreshnessDataset[0], StringComparer.Ordinal)
            .Select(group => group.OrderBy(metric => metric.Id, StringComparer.Ordinal).First())
            .GroupBy(metric => (View: metric.BaseView, content.TimeDimensions[metric.TimeDimension].Column))
            .OrderBy(group => group.Key.View, StringComparer.Ordinal)
            .Select(group => new Source(
                group.Key.View,
                group.Key.Column,
                [.. group.Select(metric => new Measure(metric.FreshnessDataset[0], metric.Expression!.Column)).OrderBy(measure => measure.Dataset, StringComparer.Ordinal)])),
    ];

    private async Task<Dictionary<string, DateOnly>> CheckAsync(
        RunContext run, IReadOnlyList<Source> sources, Dictionary<string, DateOnly?> dates, Dictionary<string, DateOnly> before)
    {
        var found = new Dictionary<string, DateOnly>(before, StringComparer.Ordinal);
        var tomorrow = IndiaTime.DateOf(time.GetUtcNow()).AddDays(1);
        foreach (var source in sources)
        {
            if (await IsDateAsync(run.Caller.Tenant, source))
            {
                continue;
            }

            var from = source.Measures.Min(measure => found.TryGetValue(measure.Dataset, out var day) && day > dates[measure.Dataset]!.Value
                ? day
                : dates[measure.Dataset]!.Value);
            var rows = await executor.LookupAsync(
                new(run, null, QueryPurpose.Lookup, SqlOf(source), [Day("@p1", from), Day("@p2", tomorrow)]) { Timeout = QueryLimit },
                CancellationToken.None);
            if (rows is [var row])
            {
                for (var i = 0; i < source.Measures.Count && i < row.Length; i++)
                {
                    var day = row[i] switch
                    {
                        DateTime moment => DateOnly.FromDateTime(moment),
                        DateOnly date => date,
                        _ => (DateOnly?)null,
                    };
                    if (day is { } newest && (!found.TryGetValue(source.Measures[i].Dataset, out var earlier) || newest > earlier))
                    {
                        found[source.Measures[i].Dataset] = newest;
                    }
                }
            }
        }

        LogChecked(run.Caller.Tenant.Identifier, found);
        return found;
    }

    /// <summary>Whether the date column of the view has a date type in this database.</summary>
    private async Task<bool> IsDateAsync(TenantContext tenant, Source source)
    {
        var described = await executor.DescribeAsync(tenant, $"SELECT f.[{source.Column}] FROM {Quoted(source.View)} AS f;", CancellationToken.None);
        return described is { ErrorNumber: null, Columns: [var column] }
            && Array.Exists(DateTypes, type => column.SqlType.StartsWith(type, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The newest day of each dataset after the day of the view. The compare converts the text, as in the queries.</summary>
    private static string SqlOf(Source source)
    {
        var days = source.Measures.Select(measure =>
            $"    MAX(CASE WHEN f.[{measure.Column}] <> 0 THEN TRY_CONVERT(date, f.[{source.Column}]) END) AS [{measure.Dataset}]");
        return $"SELECT\n{string.Join(",\n", days)}\nFROM {Quoted(source.View)} AS f\nWHERE f.[{source.Column}] > @p1 AND f.[{source.Column}] < @p2;";
    }

    private static string Quoted(string view) => string.Join('.', view.Split('.').Select(part => $"[{part}]"));

    private static QueryParameter Day(string name, DateOnly day) => new(name, SqlDbType.Date, day.ToDateTime(TimeOnly.MinValue));

    /// <param name="Earlier">The days of the last check that finished before this one, if any.</param>
    private sealed record Check(DateTimeOffset StartedAt, Task<Dictionary<string, DateOnly>> Days, Dictionary<string, DateOnly>? Earlier);

    private sealed record Source(string View, string Column, IReadOnlyList<Measure> Measures);

    private sealed record Measure(string Dataset, string Column);

    [LoggerMessage(EventId = 6224, EventName = "catalogue.data_days_checked", Level = LogLevel.Information, Message = "The newest days of tenant {Tenant} in its views: {Days}.")]
    private partial void LogChecked(string tenant, IReadOnlyDictionary<string, DateOnly> days);

    [LoggerMessage(EventId = 6225, EventName = "catalogue.data_days_check_failed", Level = LogLevel.Warning, Message = "The newest days of tenant {Tenant} could not be checked; the days of the last check are used, or none.")]
    private partial void LogFailed(Exception exception, string tenant);
}
