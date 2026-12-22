using Colorfly.Agent.Core.Audit;
using Colorfly.Agent.Core.Exports;
using Colorfly.Agent.Core.Jobs;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Colorfly.Agent.Infrastructure.Exports;

/// <summary>
/// Deletes expired files every hour (UC-EXP-05). Nobody can download them since the minute they expired. Several instances
/// can run it at the same time: deleting twice does no harm.
/// </summary>
internal sealed partial class FilePurge(
    SqlFileIndex index, IFileStore store, IAuditLog audit, IOptions<FileOptions> options, TimeProvider time, ILogger<FilePurge> logger) : BackgroundService
{
    private static readonly TimeSpan LeftoverAge = TimeSpan.FromHours(1);

    /// <summary>The migrations of a new version run while the service starts.</summary>
    private static readonly TimeSpan FirstWait = TimeSpan.FromMinutes(1);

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

                await Task.Delay(TimeSpan.FromMinutes(options.Value.PurgeMinutes), time, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // The host stops.
        }
    }

    /// <summary>One run of the job. Internal for the tests, which cannot wait an hour.</summary>
    internal async Task RunAsync(CancellationToken ct)
    {
        var deleted = new List<ExpiredFile>();
        List<ExpiredFile> batch;
        var failed = 0;
        do
        {
            batch = await index.TakeExpiredAsync(SystemJob.FilePurge, ct);
            foreach (var file in batch)
            {
                try
                {
                    store.Delete(file.Reference);
                    await index.SetDeletedAsync(file.TenantId, file.Id, ct);
                    deleted.Add(file);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    failed++; // stays "Expired" and is tried again in an hour
                    LogNotDeleted(file.Id, ex.GetType().Name);
                }
            }
        }
        while (batch.Count > 0 && failed == 0);

        var leftovers = store.DeleteLeftovers(time.GetUtcNow() - LeftoverAge);
        if (deleted.Count + failed + leftovers == 0)
        {
            return;
        }

        LogPurged(deleted.Count, failed, leftovers);
        foreach (var tenant in deleted.GroupBy(file => file.TenantId))
        {
            await audit.WriteEventAsync(
                new("files.purged", "system", failed == 0 ? AuditOutcome.Succeeded : AuditOutcome.Failed)
                {
                    TenantId = tenant.Key,
                    Payload = new Dictionary<string, object?> { ["files"] = tenant.Count(), ["bytes"] = tenant.Sum(file => file.Size) },
                },
                ct);
        }
    }

    [LoggerMessage(EventId = 9010, EventName = "files.purged", Level = LogLevel.Information, Message = "{deleted} expired files deleted, {failed} not deleted, {leftovers} unfinished files removed")]
    private partial void LogPurged(int deleted, int failed, int leftovers);

    [LoggerMessage(EventId = 9011, EventName = "files.not_deleted", Level = LogLevel.Error, Message = "File {fileId} could not be deleted: {error}")]
    private partial void LogNotDeleted(string fileId, string error);

    [LoggerMessage(EventId = 9012, EventName = "files.purge_failed", Level = LogLevel.Warning, Message = "The purge of files failed and is tried again: {error}")]
    private partial void LogFailed(string error);
}
