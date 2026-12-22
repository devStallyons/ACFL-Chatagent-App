using Colorfly.Agent.Core.Conversations;
using Colorfly.Agent.Core.Runs;
using Colorfly.Agent.Core.Scope;

namespace Colorfly.Agent.Core.Audit;

/// <summary>
/// What the caller knows about a run that has ended. The writer adds the rest of the row of <c>audit.audit_run</c> from
/// the run, its queries and its model calls, and masks the texts (E13 §3.1).
/// </summary>
/// <param name="RunId">The run; it must be stored.</param>
/// <param name="TenantId">The tenant of the run: the record is written on its tenant connection (FR-SEC-009).</param>
/// <param name="Outcome">How it ended: an outcome, <c>error</c> or <c>cancelled</c>.</param>
/// <param name="EndedAt">When it ended.</param>
/// <param name="Versions">What answered it.</param>
public sealed record AuditRunRecord(RunId RunId, Guid TenantId, string Outcome, DateTimeOffset EndedAt, AuditVersions Versions)
{
    /// <summary>Null when only the stored message has it, because the instance that worked on the run is gone.</summary>
    public string? Question { get; init; }

    public string? TranscriptionId { get; init; }

    public int? Tier { get; init; }

    /// <summary>What the answer was calculated from.</summary>
    public QuerySpec? Spec { get; init; }

    public string? ErrorCode { get; init; }

    /// <summary>Why a run was cut off: <c>requested</c>, <c>disconnected</c>, <c>shutdown</c> or <c>orphaned</c>.</summary>
    public string? EndReason { get; init; }

    public string? RefusalCategory { get; init; }

    public HierarchyScope? Scope { get; init; }

    /// <summary>Which secret of the tenant the caller used.</summary>
    public string? SecretSlot { get; init; }

    /// <summary>Milliseconds by stage.</summary>
    public IReadOnlyDictionary<string, int>? StagesMs { get; init; }

    public string? TraceId { get; init; }

    /// <summary>The instance that worked on the run; null for this one.</summary>
    public string? InstanceId { get; init; }

    /// <summary>Who vouches for the user: <c>schedule</c> for a scheduled run; null for a run of the app (<c>app</c>).</summary>
    public string? UserAssertion { get; init; }
}

/// <param name="Catalogue">Version of the catalogue.</param>
/// <param name="Prompt">Version of the prompt.</param>
/// <param name="Tools">Version of the tool schemas.</param>
/// <param name="BuildSha">Git commit, 40 hex digits.</param>
public sealed record AuditVersions(string Catalogue, string Prompt, string Tools, string BuildSha);
