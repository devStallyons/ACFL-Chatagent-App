using System.Diagnostics.Metrics;
using Colorfly.Agent.Core.Queries;
using Colorfly.Agent.SqlGuard;

namespace Colorfly.Agent.Infrastructure.Queries;

/// <summary>Metrics of E07 §8, on the agent's own meter.</summary>
internal sealed class QueryMetrics
{
    private readonly Histogram<double> duration;
    private readonly Counter<long> failures;
    private readonly Counter<long> guardRejects;

    public QueryMetrics(IMeterFactory meters)
    {
        var meter = meters.Create(new MeterOptions("Colorfly.Agent"));
        duration = meter.CreateHistogram<double>("colorfly.sql.duration", "ms", "Queries on tenant databases until the last row");
        failures = meter.CreateCounter<long>("colorfly.sql.failures", description: "Failed queries by kind, for example timeout and cost_limit");
        guardRejects = meter.CreateCounter<long>("colorfly.sql.guard_rejects", description: "Rules the SQL of the model broke");
    }

    public void Ended(Guid tenantId, QueryPurpose purpose, int? tier, TimeSpan elapsed, string? error)
    {
        duration.Record(
            elapsed.TotalMilliseconds, new("tenant_id", tenantId.ToString("D")), new("purpose", QueryNames.Of(purpose)), new("tier", tier ?? 0));
        if (error is not null)
        {
            failures.Add(1, new("tenant_id", tenantId.ToString("D")), new("kind", error.ToLowerInvariant()));
        }
    }

    /// <param name="rule">Only its family is a tag: the rest can be any name the model wrote.</param>
    public void GuardRejected(string rule) => guardRejects.Add(1, new KeyValuePair<string, object?>("rule", SqlRules.Family(rule)));
}

/// <summary>Spelling in the database and in metrics.</summary>
internal static class QueryNames
{
    public static string Of(QueryPurpose purpose) => purpose switch
    {
        QueryPurpose.Chat => "chat",
        QueryPurpose.Export => "export",
        QueryPurpose.Schedule => "schedule",
        QueryPurpose.Lookup => "lookup",
        QueryPurpose.Validate => "validate",
        _ => throw new ArgumentOutOfRangeException(nameof(purpose), purpose, null),
    };

    public static string Of(QueryFailure failure) => failure switch
    {
        QueryFailure.Timeout => "QUERY_TIMEOUT",
        QueryFailure.CostLimit => "COST_LIMIT",
        QueryFailure.PermissionDenied => "PERMISSION_DENIED",
        QueryFailure.Drift => "DRIFT",
        QueryFailure.Sql => "EXEC_ERROR",
        _ => throw new ArgumentOutOfRangeException(nameof(failure), failure, null),
    };
}
