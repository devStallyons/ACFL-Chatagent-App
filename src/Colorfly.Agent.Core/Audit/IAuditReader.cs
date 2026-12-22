namespace Colorfly.Agent.Core.Audit;

/// <summary>Reads the run records for the administration (FR-AUD-010).</summary>
public interface IAuditReader
{
    /// <summary>The newest first, at most <paramref name="limit"/>.</summary>
    /// <exception cref="Runs.RunStoreException">The agent database cannot be used.</exception>
    Task<IReadOnlyList<AuditRun>> ReadRunsAsync(AuditRunFilter filter, int limit, CancellationToken ct);
}

/// <param name="TenantId">The tenant.</param>
/// <param name="From">First day in India on which the runs started.</param>
/// <param name="To">Last day.</param>
public sealed record AuditRunFilter(Guid TenantId, DateOnly From, DateOnly To)
{
    public string? RunId { get; init; }

    public string? UserId { get; init; }

    public string? Outcome { get; init; }

    public string? ErrorCode { get; init; }
}

/// <summary>A row of <c>audit.audit_run</c> (E13 §6).</summary>
public sealed record AuditRun
{
    public required string AuditId { get; init; }

    public required string RunId { get; init; }

    public required string ThreadId { get; init; }

    public required string UserId { get; init; }

    public required string Role { get; init; }

    public required string UserAssertion { get; init; }

    public required string Client { get; init; }

    public required DateTimeOffset StartedAt { get; init; }

    public required DateTimeOffset EndedAt { get; init; }

    public required string QuestionMasked { get; init; }

    public required string Outcome { get; init; }

    public string? ErrorCode { get; init; }

    public string? EndReason { get; init; }

    public string? RefusalCategory { get; init; }

    public int? Tier { get; init; }

    public string? ReportId { get; init; }

    public string? MetricSpecJson { get; init; }

    public string? ParamsJson { get; init; }

    public string? FinalSql { get; init; }

    public string? GuardOutcome { get; init; }

    public string? GuardReasonsJson { get; init; }

    public string? DryRunResult { get; init; }

    public required int SqlAttempts { get; init; }

    public int? RowsReturned { get; init; }

    public bool? Truncated { get; init; }

    public string? StageDurationsJson { get; init; }

    public required int LlmCalls { get; init; }

    public required int TokensIn { get; init; }

    public required int TokensCacheRead { get; init; }

    public required int TokensCacheWrite { get; init; }

    public required int TokensOut { get; init; }

    public required decimal CostUsd { get; init; }

    public string? ModelId { get; init; }

    public required string CatalogueVersion { get; init; }

    public required string PromptVersion { get; init; }

    public required string ToolSchemaVersion { get; init; }

    public required string BuildSha { get; init; }

    public string? TraceId { get; init; }

    /// <summary>A question of an evaluation, not of a user.</summary>
    public bool IsEval { get; init; }
}
