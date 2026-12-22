using System.Diagnostics;
using Colorfly.Agent.Core.AgentLoop;
using Colorfly.Agent.Core.Conversations;
using Colorfly.Agent.Core.Hosting;
using Colorfly.Agent.Core.Runs;

namespace Colorfly.Agent.Core.Audit;

/// <summary>Writes the audit record of a run that has ended (E13 §3.1).</summary>
/// <param name="audit">The audit trail.</param>
/// <param name="files">Versions of the data files.</param>
/// <param name="build">Version of the service.</param>
/// <param name="agentData">The data files as the agent core uses them; null without an agent core.</param>
public sealed class RunRecorder(IAuditLog audit, IDataFileVersions files, IBuildInfo build, IAgentDataSource? agentData = null)
{
    /// <param name="ended">The run.</param>
    /// <param name="turn">The question.</param>
    /// <param name="endReason">Why it was cancelled, as in <c>audit_run.end_reason</c>; null for every other run.</param>
    /// <param name="stagesMs">Duration of the stages in ms.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The audit id.</returns>
    /// <exception cref="AuditWriteException">There may be no record.</exception>
    public Task<string> WriteAsync(EndedRun ended, UserTurn turn, string? endReason, IReadOnlyDictionary<string, int> stagesMs, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ended);
        ArgumentNullException.ThrowIfNull(turn);
        var context = ended.Context;
        return audit.WriteRunAsync(
            new(context.RunId, context.Caller.TenantId, OutcomeOf(ended), ended.EndedAt, Versions(context.Data))
            {
                Question = turn.Text,
                TranscriptionId = turn.TranscriptionId,
                Tier = ended.Outcome?.Tier,
                Spec = context.Journal.AnsweredSpec,
                ErrorCode = ended.Error is { } code ? RunErrorCodes.NameOf(code) : null,
                EndReason = endReason,
                RefusalCategory = context.Journal.RefusalCategory,
                Scope = context.Scope,
                SecretSlot = context.Caller.Tenant.SecretSlot.ToString(),
                StagesMs = stagesMs,
                TraceId = Activity.Current?.TraceId.ToString(),
            },
            ct);
    }

    /// <summary>For a run whose instance is gone: what the database still knows.</summary>
    /// <exception cref="AuditWriteException">There may be no record.</exception>
    public Task<string> WriteOrphanAsync(OrphanedRun run, DateTimeOffset endedAt, CancellationToken ct) => audit.WriteRunAsync(
        new(run.RunId, run.TenantId, "error", endedAt, Versions())
        {
            ErrorCode = RunErrorCodes.NameOf(RunErrorCode.Internal),
            EndReason = "orphaned",
            InstanceId = run.InstanceId,
        },
        ct);

    /// <summary>
    /// For the run of a scheduled occurrence (E13 §3.1, 3a): <c>client = scheduler</c> comes from the run,
    /// <c>user_assertion = schedule</c>, and there is no question and no model call.
    /// </summary>
    /// <param name="runId">The run of the occurrence; it must be stored.</param>
    /// <param name="tenantId">The tenant of the schedule.</param>
    /// <param name="outcome"><c>answered</c>, <c>error</c> or <c>cancelled</c>.</param>
    /// <param name="endedAt">When it ended.</param>
    /// <param name="tier">Tier of the saved query.</param>
    /// <param name="spec">The saved query; null when it could not be read.</param>
    /// <param name="errorCode">The reason code of a run that did not deliver.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The audit id.</returns>
    /// <exception cref="AuditWriteException">There may be no record.</exception>
    public Task<string> WriteScheduledAsync(
        RunId runId, Guid tenantId, string outcome, DateTimeOffset endedAt, int? tier, QuerySpec? spec, string? errorCode, CancellationToken ct) => audit.WriteRunAsync(
        new(runId, tenantId, outcome, endedAt, Versions())
        {
            Tier = tier,
            Spec = spec,
            ErrorCode = errorCode,
            UserAssertion = "schedule",
            TraceId = Activity.Current?.TraceId.ToString(),
        },
        ct);

    /// <summary>As in the audit record and the metrics.</summary>
    public static string OutcomeOf(EndedRun ended) => ended?.Status switch
    {
        RunStatus.Cancelled => "cancelled",
        RunStatus.Finished when ended.Outcome is { } outcome => RunOutcomes.NameOf(outcome.Kind),
        _ => "error",
    };

    /// <param name="pinned">The data files the run started with; a catalogue published since does not count for it.</param>
    private AuditVersions Versions(AgentData? pinned = null) => (pinned ?? agentData?.Current) is { } data
        ? new(data.CatalogueVersion, data.PromptVersion, data.ToolManifestVersion, build.BuildSha)
        : new(files.CatalogueVersion, files.PromptVersion, files.ToolsVersion, build.BuildSha);
}
