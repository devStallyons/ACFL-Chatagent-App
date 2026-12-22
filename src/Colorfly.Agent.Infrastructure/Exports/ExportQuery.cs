using Colorfly.Agent.Catalogue;
using Colorfly.Agent.Catalogue.Running;
using Colorfly.Agent.Catalogue.Specs;
using Colorfly.Agent.Core.Answers;
using Colorfly.Agent.Core.Exports;
using Colorfly.Agent.Core.Language;
using Colorfly.Agent.Core.Queries;
using Colorfly.Agent.Core.Runs;
using Colorfly.Agent.Core.Runs.Events;
using Colorfly.Agent.Core.Scope;
using Colorfly.Agent.Core.Tenancy;
using Colorfly.Agent.Core.Tools;
using Colorfly.Agent.Infrastructure.Queries;
using Microsoft.Extensions.Options;

namespace Colorfly.Agent.Infrastructure.Exports;

/// <summary>
/// Runs the query of an answer once more with the row cap of exports, when the answer did not have all rows (UC-EXP-01
/// step 4). It takes the path of every other query, and the row scope is read from the database again: the rights of the
/// user may have changed since the answer (BR-EXP-E09-48).
/// </summary>
internal sealed class ExportQuery(
    IScopeResolver scopes, ICatalogue catalogue, QueryRunner runner, Tier3Pipeline pipeline, IOptions<QueryOptions> options, ICatalogueOverrides? overrides = null)
{
    /// <exception cref="ExportException">The query cannot be run any more.</exception>
    public async Task<DataAnswer> RunAsync(ToolCall toolCall, DataAnswer answer, CancellationToken ct)
    {
        var old = toolCall.Run;
        if (answer.Spec.Kind == SpecKind.Sql && !ToolRegistry.MayUseTier3(old.Caller))
        {
            throw Failed(Tier3Errors.NotAvailable); // the tenant or the role has lost Tier 3 since the answer
        }

        var resolved = await scopes.ResolveAsync(old.Caller.Tenant, old.Caller.UserId, old.Caller.Role, bypassCache: true, ct);
        var scope = resolved.Scope ?? throw Failed($"the user has no row scope any more ({resolved.Reason})");
        var run = new RunContext(old.RunId, old.ThreadId, old.Caller, old.StartedAt);
        run.SetScope(scope);
        try
        {
            var fresh = answer.Spec.Kind == SpecKind.Sql
                ? await RunSqlAsync(run, answer, ct)
                : await RunCompiledAsync(toolCall with { Run = run }, answer, ct);
            return fresh with { Scope = new(scope.Role, scope.UserCode, scope.Node) };
        }
        catch (SpecException ex)
        {
            throw Failed(ex.Message);
        }
        catch (TimeRangeException ex)
        {
            throw Failed(ex.Message);
        }
        catch (QueryFailedException ex)
        {
            throw Failed(QueryNames.Of(ex.Failure), retryable: true);
        }
        catch (TenantDbUnavailableException)
        {
            throw Failed(TenantDbUnavailableException.ErrorCode, retryable: true);
        }
    }

    private async Task<DataAnswer> RunCompiledAsync(ToolCall toolCall, DataAnswer answer, CancellationToken ct)
    {
        // The catalogue may have changed, and a role may have lost an entry.
        var view = await catalogue.ViewAsync(overrides, toolCall.Run.Caller, ct);
        var spec = new SpecChecker(view).Check(answer.Spec with { ResultHandle = null });
        var periods = await runner.PeriodsOfAsync(toolCall, view, spec, range: null, ct);
        var result = await runner.RunAsync(toolCall, view, spec, periods, patched: null, ct, options.Value.CapOf(QueryPurpose.Export));
        return result.Data ?? throw Failed(result.Error?.Message ?? "no result");
    }

    /// <summary>SQL of the model is never trusted because it was accepted before (BR-SQL-E07-12).</summary>
    private async Task<DataAnswer> RunSqlAsync(RunContext run, DataAnswer answer, CancellationToken ct)
    {
        var outcome = await pipeline.RunAsync(run, answer.Spec.Sql!, QueryPurpose.Export, attempt: 1, ct);
        return outcome.Result is { } stored
            ? answer with { Spec = answer.Spec with { ResultHandle = stored.Handle }, View = stored.ModelView }
            : throw Failed(outcome.Failure!.Code);
    }

    /// <param name="reason">Why, for the model and the audit trail.</param>
    /// <param name="retryable">The database was away or slow: the job RenderExport tries once more (UC-EXP-02 E1).</param>
    private static ExportException Failed(string reason, bool retryable = false) => new(
        ExportErrors.SourceFailed, $"The complete data could not be read again: {reason}. Tell the user that there is no file, and suggest a shorter period or a filter.")
    {
        Retryable = retryable,
    };
}
