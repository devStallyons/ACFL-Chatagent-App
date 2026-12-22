using Colorfly.Agent.Core.Runs;
using Microsoft.Extensions.Options;

namespace Colorfly.Agent.Api.Chat;

/// <summary>Finds the cancel requests for runs of this instance that another instance received (E03 §3.3 step 2).</summary>
internal sealed partial class CancelPoller(
    IRunStore store, RunRegistry runs, InstanceName instance, IOptions<ChatApiOptions> options, TimeProvider time, ILogger<CancelPoller> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = TimeSpan.FromMilliseconds(options.Value.CancelPollMilliseconds);
        var failing = false;
        while (true)
        {
            try
            {
                await Task.Delay(interval, time, stoppingToken);
                if (runs.IsEmpty)
                {
                    continue;
                }

                // One tenant connection per tenant with a run here: row-level security shows each only its own runs.
                foreach (var tenantId in runs.Tenants())
                {
                    foreach (var runId in await store.GetCancelRequestsAsync(tenantId, instance.Value, stoppingToken))
                    {
                        runs.Cancel(runId, CancelReason.Requested);
                    }
                }

                failing = false;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                if (!failing)
                {
                    LogFailed(ex.GetType().Name); // only the first time: it runs several times a second
                }

                failing = true;
            }
        }
    }

    [LoggerMessage(EventId = 3050, EventName = "api.cancel_poll_failed", Level = LogLevel.Warning, Message = "Cancel requests cannot be read: {error}")]
    private partial void LogFailed(string error);
}
