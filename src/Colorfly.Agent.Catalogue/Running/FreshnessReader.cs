using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using Colorfly.Agent.Core.Catalogues;
using Colorfly.Agent.Core.Queries;
using Colorfly.Agent.Core.Runs;
using Microsoft.Extensions.Logging;

namespace Colorfly.Agent.Catalogue.Running;

/// <summary>Newest day of every dataset of a tenant (DATA-008), read once in a run.</summary>
/// <param name="dayCheck">Checks the days of text date columns; null leaves the days of the view as they are.</param>
internal sealed partial class FreshnessReader(
    ITenantQueryExecutor executor, TimeProvider time, ILogger<FreshnessReader> logger, DataDayCheck? dayCheck = null) : IDataDatesPrefetch
{
    public const string View = "ai.data_freshness";

    /// <summary>
    /// How old the last good read of a tenant may be to stand in for a read that timed out. Data is loaded once a day, so
    /// its days are still right; without them "today" and "this month" would end on today instead of on the data.
    /// </summary>
    public static readonly TimeSpan EarlierReadAge = TimeSpan.FromMinutes(10);

    private const string Sql = """
        SELECT TOP (20)
            f.[dataset] AS [dataset],
            f.[as_of_date] AS [as_of_date]
        FROM [ai].[data_freshness] AS f
        ORDER BY f.[dataset] ASC;
        """;

    /// <summary>What <see cref="ReadAsync"/> gives when the view could not be read.</summary>
    public static readonly IReadOnlyDictionary<string, DateOnly?> Unreadable = new Dictionary<string, DateOnly?>();

    private readonly ConditionalWeakTable<RunContext, Task<IReadOnlyDictionary<string, DateOnly?>>> byRun = [];

    /// <summary>The last good read of every tenant, by its identifier.</summary>
    private readonly ConcurrentDictionary<string, EarlierRead> lastGood = new(StringComparer.Ordinal);

    /// <returns>The days by dataset. An unknown dataset is missing or null: then the answer warns (BR-AGT-E05-20).</returns>
    public Task<IReadOnlyDictionary<string, DateOnly?>> ReadAsync(RunContext run, CancellationToken ct) =>
        byRun.GetValue(run, key => LoadAsync(key, ct)).WaitAsync(ct);

    /// <summary>Starts the read of the run on the thread pool; the first data tool waits for the same read.</summary>
    public void Start(RunContext run, CancellationToken ct) =>
        _ = Task.Run(() => ReadAsync(run, ct), CancellationToken.None).ContinueWith(
            static read => _ = read.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

    private async Task<IReadOnlyDictionary<string, DateOnly?>> LoadAsync(RunContext run, CancellationToken ct)
    {
        try
        {
            var rows = await executor.LookupAsync(new(run, null, QueryPurpose.Lookup, Sql.ReplaceLineEndings("\n"), []), ct);
            var dates = rows.ToDictionary(row => Convert.ToString(row[0], CultureInfo.InvariantCulture)!, row => DayOf(row[1]), StringComparer.Ordinal);
            if (dayCheck is not null)
            {
                dates = await dayCheck.ApplyAsync(run, dates, ct);
            }

            lastGood[run.Caller.Tenant.Identifier] = new(dates, time.GetUtcNow());
            return dates;
        }
        catch (QueryFailedException ex) when (ex.Failure == QueryFailure.Timeout
            && lastGood.TryGetValue(run.Caller.Tenant.Identifier, out var earlier) && time.GetUtcNow() - earlier.ReadAt <= EarlierReadAge)
        {
            LogEarlier(ex, run.Caller.Tenant.Identifier, earlier.ReadAt);
            return earlier;
        }
        catch (QueryFailedException ex)
        {
            // Without the dates an answer is still right; it only cannot say how new the data is.
            LogFailed(ex, run.Caller.Tenant.Identifier);
            return Unreadable;
        }
        catch
        {
            byRun.Remove(run); // the next tool call tries again
            throw;
        }
    }

    private static DateOnly? DayOf(object? value) => value switch
    {
        DateOnly day => day,
        DateTime time => DateOnly.FromDateTime(time),
        _ => null,
    };

    /// <summary>The days of an earlier good read, given when the read of a run timed out.</summary>
    /// <param name="dates">The days by dataset.</param>
    /// <param name="readAt">When they were read.</param>
    public sealed class EarlierRead(IDictionary<string, DateOnly?> dates, DateTimeOffset readAt) : ReadOnlyDictionary<string, DateOnly?>(dates)
    {
        public DateTimeOffset ReadAt { get; } = readAt;
    }

    [LoggerMessage(EventId = 6223, EventName = "catalogue.dates_from_earlier_read", Level = LogLevel.Warning, Message = "The data dates of tenant {Tenant} timed out; the read of {ReadAt:o} is used.")]
    private partial void LogEarlier(Exception exception, string tenant, DateTimeOffset readAt);

    [LoggerMessage(EventId = 6220, EventName = "catalogue.dates_unreadable", Level = LogLevel.Warning, Message = "The data dates of tenant {Tenant} cannot be read.")]
    private partial void LogFailed(Exception exception, string tenant);
}
