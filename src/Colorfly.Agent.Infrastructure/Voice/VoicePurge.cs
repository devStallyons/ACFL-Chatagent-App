using Colorfly.Agent.Core.Audit;
using Colorfly.Agent.Core.Jobs;
using Colorfly.Agent.Core.Runs;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Colorfly.Agent.Infrastructure.Voice;

/// <summary>
/// The backstop of BR-VOX-E12-05 (E12 §8): every hour it deletes any file in the voice temp path older than 24 h (none
/// is expected: audio stays in memory) and the metadata rows past retention. Several instances may run it at once.
/// </summary>
internal sealed partial class VoicePurge(
    VoiceStore store, IAuditLog audit, IOptionsMonitor<VoiceOptions> options, VoiceClock clock, ILogger<VoicePurge> logger) : BackgroundService
{
    private static readonly TimeSpan FirstWait = TimeSpan.FromMinutes(1); // the migrations run while the service starts

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(FirstWait, stoppingToken);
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

                await Task.Delay(TimeSpan.FromMinutes(options.CurrentValue.PurgeMinutes), stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // The host stops.
        }
    }

    /// <summary>One run. Internal for the tests, which cannot wait an hour.</summary>
    /// <returns>Audio files and rows deleted.</returns>
    internal async Task<(int Files, int Rows)> RunAsync(CancellationToken ct)
    {
        var settings = options.CurrentValue;
        var now = clock.GetUtcNow();
        var files = DeleteOldAudio(settings.TempPath, now - TimeSpan.FromHours(settings.AudioMaxAgeHours));
        var rows = 0;
        try
        {
            rows = await store.PurgeAsync(SystemJob.VoicePurge, now - TimeSpan.FromDays(settings.RetentionDays), ct);
        }
        catch (RunStoreException ex)
        {
            LogFailed(ex.Message);
        }

        if (files + rows > 0)
        {
            LogPurged(files, rows);
            await audit.WriteEventAsync(
                new("voice.purged", "system", AuditOutcome.Succeeded) { Payload = new Dictionary<string, object?> { ["audioFiles"] = files, ["rows"] = rows } },
                ct);
        }

        return (files, rows);
    }

    private int DeleteOldAudio(string path, DateTimeOffset before)
    {
        if (!Directory.Exists(path))
        {
            return 0;
        }

        var deleted = 0;
        foreach (var file in new DirectoryInfo(path).EnumerateFiles("*", SearchOption.AllDirectories))
        {
            try
            {
                if (file.LastWriteTimeUtc < before.UtcDateTime)
                {
                    file.Delete();
                    deleted++;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                LogNotDeleted(ex.GetType().Name); // tried again in an hour
            }
        }

        return deleted;
    }

    [LoggerMessage(EventId = 12010, EventName = "voice.purged", Level = LogLevel.Information, Message = "{files} audio files older than 24 h and {rows} transcription rows past retention deleted")]
    private partial void LogPurged(int files, int rows);

    [LoggerMessage(EventId = 12011, EventName = "voice.not_deleted", Level = LogLevel.Error, Message = "An audio file could not be deleted: {error}")]
    private partial void LogNotDeleted(string error);

    [LoggerMessage(EventId = 12012, EventName = "voice.purge_failed", Level = LogLevel.Warning, Message = "The purge of voice data failed and is tried again: {error}")]
    private partial void LogFailed(string error);
}
