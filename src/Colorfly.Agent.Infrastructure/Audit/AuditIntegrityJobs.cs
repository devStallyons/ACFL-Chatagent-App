using Colorfly.Agent.Core.Audit;
using Colorfly.Agent.Core.Language;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Colorfly.Agent.Infrastructure.Audit;

/// <summary>
/// The jobs of E13 §8 for the audit trail: <c>ledger-digest-export</c> every day at 02:00 IST (BR-AUD-E13-06) and
/// <c>audit-verify</c> every Sunday at 03:00 IST. A failed run is logged and the next one comes at its time.
/// </summary>
internal sealed partial class AuditIntegrityJobs(IAuditIntegrity integrity, TimeProvider time, ILogger<AuditIntegrityJobs> logger) : BackgroundService
{
    private static readonly TimeSpan DigestAt = TimeSpan.FromHours(2);
    private static readonly TimeSpan VerifyAt = TimeSpan.FromHours(3);

    /// <summary>The next daily digest after <paramref name="now"/>.</summary>
    internal static DateTimeOffset NextDigest(DateTimeOffset now) => Next(now, DigestAt, _ => true);

    /// <summary>The next Sunday verification after <paramref name="now"/>.</summary>
    internal static DateTimeOffset NextVerify(DateTimeOffset now) => Next(now, VerifyAt, day => day.DayOfWeek == DayOfWeek.Sunday);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (true)
            {
                var now = time.GetUtcNow();
                var (digest, verify) = (NextDigest(now), NextVerify(now));
                var next = digest < verify ? digest : verify;
                await Task.Delay(next - now, time, stoppingToken);
                try
                {
                    if (next == digest)
                    {
                        await integrity.ExportDigestAsync(null, stoppingToken);
                    }
                    else
                    {
                        await integrity.VerifyAsync(new("system"), stoppingToken);
                    }
                }
                catch (AuditWriteException ex)
                {
                    LogFailed(next == digest ? "ledger-digest-export" : "audit-verify", ex.Message);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // The host stops.
        }
    }

    private static DateTimeOffset Next(DateTimeOffset now, TimeSpan at, Func<DateOnly, bool> wanted)
    {
        for (var day = IndiaTime.DateOf(now); ; day = day.AddDays(1))
        {
            var start = IndiaTime.StartOf(day) + at;
            if (start > now && wanted(day))
            {
                return start;
            }
        }
    }

    [LoggerMessage(EventId = 13062, EventName = "audit.job_failed", Level = LogLevel.Error, Message = "The audit job {job} failed: {error}")]
    private partial void LogFailed(string job, string error);
}
