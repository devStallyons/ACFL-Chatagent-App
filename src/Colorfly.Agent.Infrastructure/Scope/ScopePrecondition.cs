using Colorfly.Agent.Core.Audit;
using Colorfly.Agent.Core.Runs;
using Colorfly.Agent.Core.Scope;
using Microsoft.Extensions.Logging;

namespace Colorfly.Agent.Infrastructure.Scope;

/// <summary>Gives the run its row scope, or ends it before any model call and data query (BR-SEC-E15-19).</summary>
internal sealed partial class ScopePrecondition(IScopeResolver resolver, IAuditLog audit, ILogger<ScopePrecondition> logger) : IRunPrecondition
{
    public async Task CheckAsync(RunContext run, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(run);
        var caller = run.Caller;
        var result = await resolver.ResolveAsync(caller.Tenant, caller.UserId, caller.Role, bypassCache: false, ct);
        if (result.Scope is { } scope)
        {
            run.SetScope(scope);
            return;
        }

        try
        {
            await audit.WriteEventAsync(
                new("security.scope_unresolved", caller.UserId, AuditOutcome.Failed)
                {
                    TenantId = caller.TenantId,
                    RunId = run.RunId.Value,
                    Payload = new Dictionary<string, object?> { ["userCode"] = caller.UserId, ["role"] = caller.Role, ["reason"] = result.Reason },
                },
                CancellationToken.None);
        }
        catch (AuditWriteException ex)
        {
            LogAuditFailed(run.RunId.Value, ex.Message);
        }

        throw new RunFailedException(RunErrorCode.ScopeUnresolved, $"The user has no row scope: {result.Reason}.");
    }

    [LoggerMessage(EventId = 6103, EventName = "scope.audit_failed", Level = LogLevel.Error, Message = "Run {RunId} had no row scope; the audit event is missing: {Error}")]
    private partial void LogAuditFailed(string runId, string error);
}
