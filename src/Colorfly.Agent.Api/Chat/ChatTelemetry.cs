using System.Diagnostics;
using System.Diagnostics.Metrics;
using Colorfly.Agent.Api.Telemetry;
using Colorfly.Agent.Core.Audit;
using Colorfly.Agent.Core.Runs;

namespace Colorfly.Agent.Api.Chat;

/// <summary>Spans and metrics of the <c>/v1</c> API and its runs (E03 §8.3, E13 §5.4).</summary>
internal sealed class ChatTelemetry : IDisposable
{
    public const string SourceName = TelemetrySetup.MeterName;

    /// <summary>Upper bounds in seconds; around the goals of 1, 10, 20 and 35 s (NFR-PERF-001 to -003).</summary>
    private static readonly InstrumentAdvice<double> Seconds =
        new() { HistogramBucketBoundaries = [0.05, 0.1, 0.25, 0.5, 1, 2, 3, 5, 7.5, 10, 15, 20, 25, 30, 35, 45, 60] };

    private readonly ActivitySource source = new(SourceName);
    private readonly Counter<long> requests;
    private readonly Counter<long> authFailures;
    private readonly Counter<long> rateLimited;
    private readonly Counter<long> errors;
    private readonly Counter<long> feedback;
    private readonly Counter<long> foreignReferences;
    private readonly UpDownCounter<long> activeStreams;
    private readonly Counter<long> runs;
    private readonly Histogram<double> runDuration;
    private readonly Histogram<double> stageDuration;
    private readonly Histogram<double> firstText;

    public ChatTelemetry(IMeterFactory meters)
    {
        var meter = meters.Create(TelemetrySetup.MeterName);
        requests = meter.CreateCounter<long>("colorfly.api.requests");
        authFailures = meter.CreateCounter<long>("colorfly.api.auth_failures");
        rateLimited = meter.CreateCounter<long>("colorfly.api.rate_limited");
        errors = meter.CreateCounter<long>("colorfly.errors");
        feedback = meter.CreateCounter<long>("colorfly.feedback");
        foreignReferences = meter.CreateCounter<long>("colorfly.security.foreign_id_access");
        activeStreams = meter.CreateUpDownCounter<long>("colorfly.api.active_streams");
        runs = meter.CreateCounter<long>("colorfly.runs", "{run}", "Runs that have ended");
        runDuration = meter.CreateHistogram("colorfly.run.duration", "s", "Time from the start of a run to its end", tags: null, Seconds);
        stageDuration = meter.CreateHistogram("colorfly.stage.duration", "s", "Time in one step of a run", tags: null, Seconds);
        firstText = meter.CreateHistogram("colorfly.run.first_text", "s", "Time from the start of a run to its first text", tags: null, Seconds);
    }

    public Activity? StartSpan(string name) => source.StartActivity(name);

    /// <param name="route">The route pattern, never the path: a caller could send any number of paths.</param>
    /// <param name="status">HTTP status.</param>
    public void CountRequest(string route, int status) => requests.Add(1, new("route", route), new("status", status));

    public void CountAuthFailure() => authFailures.Add(1);

    public void CountRateLimited(string limit) => rateLimited.Add(1, new KeyValuePair<string, object?>("scope", limit));

    /// <param name="code">Code of the catalogue.</param>
    /// <param name="tenantId">Null before the caller is known.</param>
    public void CountError(string code, Guid? tenantId) => errors.Add(1, new("code", code), Tenant(tenantId));

    public void CountFeedback(string rating, Guid tenantId) => feedback.Add(1, new("rating", rating), Tenant(tenantId));

    /// <param name="entity">One of <c>RefTypes</c>.</param>
    /// <param name="tenantId">Tenant of the caller, not of the owner.</param>
    public void CountForeignReference(string entity, Guid tenantId) => foreignReferences.Add(1, new("entity", entity), Tenant(tenantId));

    /// <param name="run">The run, as the client saw it end.</param>
    /// <param name="stagesMs">Milliseconds by step.</param>
    /// <param name="untilText">Null when no text was sent.</param>
    public void RunEnded(EndedRun run, IReadOnlyDictionary<string, int> stagesMs, TimeSpan? untilText)
    {
        var caller = run.Context.Caller;
        var (tenant, tier) = (Tenant(caller.TenantId), new KeyValuePair<string, object?>("tier", run.Outcome?.Tier));
        var outcome = new KeyValuePair<string, object?>("outcome", RunRecorder.OutcomeOf(run));
        runs.Add(1, tenant, outcome, tier, new("client", caller.Client), new("scheduled", false));
        runDuration.Record((run.EndedAt - run.Context.StartedAt).TotalSeconds, tenant, tier, outcome);
        foreach (var (stage, ms) in stagesMs)
        {
            stageDuration.Record(ms / 1000.0, tenant, new("stage", stage), tier);
        }

        if (untilText is { } time)
        {
            firstText.Record(time.TotalSeconds, tenant, tier);
        }
    }

    public void StreamOpened() => activeStreams.Add(1);

    public void StreamClosed() => activeStreams.Add(-1);

    public void Dispose() => source.Dispose();

    private static KeyValuePair<string, object?> Tenant(Guid? tenantId) => new("tenant_id", tenantId?.ToString("D"));
}
