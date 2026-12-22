using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Colorfly.Agent.Infrastructure.Catalogues;

/// <summary>
/// Job <c>catalogue-poll</c> (E14 §8.3): every <c>Catalogue:PollSeconds</c> each instance loads the Active version if it has
/// changed, without a restart (FR-CAT-007), and the active approved examples. It looks every second whether the time has come, by the clock of the service.
/// </summary>
/// <param name="ready">Completes when the agent database has been migrated.</param>
internal sealed partial class CataloguePoller(
    CatalogueSource source, Func<Task> ready, IOptions<CatalogueOptions> options, TimeProvider time, ILogger<CataloguePoller> logger, ExampleStore? examples = null)
    : BackgroundService
{
    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await ready().WaitAsync(stoppingToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return; // the start of the service has failed and is reported there
        }

        var every = TimeSpan.FromSeconds(options.Value.PollSeconds);
        long? last = null;
        var failed = false;
        while (!stoppingToken.IsCancellationRequested)
        {
            if (last is null || time.GetElapsedTime(last.Value) >= every)
            {
                last = time.GetTimestamp();
                try
                {
                    await source.RefreshAsync(stoppingToken);
                    if (examples is not null)
                    {
                        await examples.RefreshAsync(stoppingToken); // approved examples of other instances (FR-CAT-011)
                    }

                    failed = false;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // The catalogue stays as it is; a problem is logged once until it is gone.
                    if (!failed)
                    {
                        LogFailed(ex.Message);
                    }

                    failed = true;
                }
            }

            try
            {
                await Task.Delay(Tick, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    [LoggerMessage(EventId = 6215, EventName = "catalogue.poll_failed", Level = LogLevel.Warning, Message = "The active catalogue version could not be read: {Error}")]
    private partial void LogFailed(string error);
}
