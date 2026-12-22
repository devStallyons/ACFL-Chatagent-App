using System.Diagnostics;
using Colorfly.Agent.Core.Audit;
using Colorfly.Agent.Core.Runs;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Colorfly.Agent.Infrastructure.Conversations.Jobs;

/// <summary>What one run of the purge did.</summary>
/// <param name="Counts">Rows per entity.</param>
/// <param name="Failed">True when a batch failed and was rolled back.</param>
/// <param name="ConsecutiveFailures">Runs in a row that failed, this one included.</param>
internal sealed record PurgeReport(IReadOnlyDictionary<string, int> Counts, bool Failed, int ConsecutiveFailures);

/// <summary>
/// The hourly job <c>conversation-retention-purge</c> (E04 UC-CONV-06, FR-CONV-009, DR-0076): result sets past their expiry,
/// threads deleted by their user, and threads without activity for <see cref="RetentionOptions.ConversationDays"/>, with
/// their messages, summaries, last-query specs, results, confirmations and PII token maps; their files go to the file purge
/// (E09). Audit, <c>usage_daily</c> and <c>llm_call</c> are never touched. Each batch is one transaction; a batch that
/// fails is rolled back and tried again next time, and 3 failed runs in a row raise an alert [ASSUMPTION E04 §3.6 E1].
/// Several instances may run it at once: each takes other rows (READPAST).
/// </summary>
internal sealed partial class ConversationPurgeJob(
    ConversationPurgeStore store, IAuditLog audit, IOptionsMonitor<RetentionOptions> options, TimeProvider time, ILogger<ConversationPurgeJob> logger)
    : BackgroundService
{
    public const string Name = "conversation-retention-purge";
    public const int AlertAfter = 3;

    /// <summary>The migrations of a new version run while the service starts, and tests must not meet a run of their own.</summary>
    private static readonly TimeSpan FirstWait = TimeSpan.FromMinutes(10);

    private int consecutiveFailures;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(FirstWait, time, stoppingToken);
            while (true)
            {
                try
                {
                    await RunAsync(stoppingToken);
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    LogFailed(ex.GetType().Name); // an exception that leaves here would stop the whole host
                }

                await Task.Delay(TimeSpan.FromMinutes(options.CurrentValue.PurgeMinutes), time, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // The host stops.
        }
    }

    /// <summary>One run of the job. Internal for the tests, which cannot wait an hour.</summary>
    internal async Task<PurgeReport> RunAsync(CancellationToken ct)
    {
        var settings = options.CurrentValue;
        var started = Stopwatch.GetTimestamp();
        var now = time.GetUtcNow();
        var counts = new Dictionary<string, int>(StringComparer.Ordinal) { ["expiredResults"] = 0 };
        foreach (var name in ThreadContent.CountNames)
        {
            counts[name] = 0;
        }

        var failed = false;
        try
        {
            int results;
            do
            {
                results = await store.PurgeResultsAsync(now, settings.PurgeBatchSize, ct);
                counts["expiredResults"] += results;
            }
            while (results == settings.PurgeBatchSize);

            var threadBatch = Math.Max(1, settings.PurgeBatchSize / 10);
            int threads;
            do
            {
                var batch = await store.PurgeThreadsAsync(now, now.AddDays(-settings.ConversationDays), threadBatch, ct);
                foreach (var (name, value) in batch)
                {
                    counts[name] += value;
                }

                threads = batch.First(count => count.Key == "threads").Value;
            }
            while (threads == threadBatch);
        }
        catch (RunStoreException ex)
        {
            failed = true; // the batch was rolled back; the next run tries again
            LogBatchFailed(ex.Message);
        }

        var failures = 0;
        if (failed)
        {
            failures = Interlocked.Increment(ref consecutiveFailures);
        }
        else
        {
            Interlocked.Exchange(ref consecutiveFailures, 0);
        }

        var milliseconds = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        LogPurged(counts["threads"], counts["expiredResults"] + counts["results"], failures);
        await AuditAsync("purge_job", failed ? AuditOutcome.Failed : AuditOutcome.Succeeded, new Dictionary<string, object?>
        {
            ["job"] = Name,
            ["counts"] = counts,
            ["durationMs"] = milliseconds,
            ["failures"] = failures,
        });
        if (failures >= AlertAfter)
        {
            LogAlert(failures);
            await AuditAsync("alert.raised", AuditOutcome.Failed, new Dictionary<string, object?> { ["rule"] = "purge_failed", ["job"] = Name, ["failures"] = failures });
        }

        return new(counts, failed, failures);
    }

    private async Task AuditAsync(string type, AuditOutcome outcome, Dictionary<string, object?> payload)
    {
        try
        {
            await audit.WriteEventAsync(new(type, "system", outcome) { Payload = payload }, CancellationToken.None);
        }
        catch (AuditWriteException ex)
        {
            LogNotAudited(type, ex.Message); // the purge itself is done
        }
    }

    [LoggerMessage(EventId = 4010, EventName = "conv.purged", Level = LogLevel.Information, Message = "Retention purge: {threads} threads and {results} results purged, {failures} failed runs in a row")]
    private partial void LogPurged(int threads, int results, int failures);

    [LoggerMessage(EventId = 4011, EventName = "conv.purge_batch_failed", Level = LogLevel.Error, Message = "A batch of the retention purge failed and was rolled back: {error}")]
    private partial void LogBatchFailed(string error);

    [LoggerMessage(EventId = 4012, EventName = "conv.purge_alert", Level = LogLevel.Critical, Message = "ALERT: the retention purge has failed {failures} times in a row")]
    private partial void LogAlert(int failures);

    [LoggerMessage(EventId = 4013, EventName = "conv.purge_failed", Level = LogLevel.Warning, Message = "The retention purge failed and is tried again: {error}")]
    private partial void LogFailed(string error);

    [LoggerMessage(EventId = 4014, EventName = "conv.purge_not_audited", Level = LogLevel.Error, Message = "The audit event {type} of the retention purge was not stored: {error}")]
    private partial void LogNotAudited(string type, string error);
}
