using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Colorfly.Agent.Core.AgentLoop;
using Colorfly.Agent.Core.Audit;
using Colorfly.Agent.Core.Conversations;
using Colorfly.Agent.Core.Queries;
using Colorfly.Agent.Core.Results;
using Colorfly.Agent.Core.Runs;
using Colorfly.Agent.Core.Scope;
using Colorfly.Agent.Core.Tenancy;
using Colorfly.Agent.SqlGuard;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Colorfly.Agent.Infrastructure.Queries;

/// <summary>
/// One attempt of model SQL (E07 §3.2): parse, policy, row cap, row scope, dry run, execution, in this order. The scope
/// comes after the guard because it uses syntax that the guard does not allow. A stored statement goes through all of it
/// again when an export or schedule runs it, with the scope and cap of that run (BR-SQL-E07-12).
/// </summary>
internal sealed partial class Tier3Pipeline(
    TSqlGuard guard,
    TenantQueryExecutor executor,
    IAiViews views,
    IAuditLog audit,
    QueryMetrics metrics,
    IOptions<QueryOptions> options,
    TimeProvider time,
    ILogger<Tier3Pipeline> logger)
{
    private const int MaxColumns = 100;

    /// <summary>SQL Server cannot make a plan with the hints of the query.</summary>
    private const int NoPlanError = 8622;

    private const string WithoutLoopJoins = "\nOPTION (HASH JOIN, MERGE JOIN, OPTIMIZE FOR UNKNOWN)";

    private readonly QueryOptions options = options.Value;

    /// <param name="run">The run, with its row scope.</param>
    /// <param name="sql">What the model wrote, or <see cref="QuerySpec.Sql"/> of an earlier answer.</param>
    /// <param name="purpose">Decides the row cap.</param>
    /// <param name="attempt">Number of the attempt in the run.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The accepted statement with its result, or the reason why there is none.</returns>
    /// <exception cref="TenantDbUnavailableException">The tenant database cannot be reached.</exception>
    public async Task<Tier3Outcome> RunAsync(RunContext run, string sql, QueryPurpose purpose, int attempt, CancellationToken ct)
    {
        var scope = run.RequireScope();
        var log = new QueryExecution(run, 3, purpose, sql, sql, time.GetUtcNow()) { Attempt = new(attempt, sql, "{}", null) };
        var started = time.GetTimestamp();

        var (accepted, scoped, failure) = Guard(sql, purpose, scope);
        var tried = new Tier3Attempt(attempt, sql, GuardJson(failure, accepted?.Metrics), null);
        await AuditScopeAsync(run, accepted?.Accepted, scoped, failure);
        if (scoped is null)
        {
            return await RejectAsync(failure!, log with { Attempt = tried });
        }

        // The views of the dumps have no index: with loop joins SQL Server builds them again for every dealer of the scope.
        var text = MayForbidLoopJoins(accepted!.Accepted!.Views) ? scoped.Text + WithoutLoopJoins : scoped.Text;
        log = log with { ObjectOrSql = text, Sql = text };
        IReadOnlyList<QueryParameter> parameters =
        [
            .. scoped.Keys.Select(key => new QueryParameter(ScopeParameters.NameOf(key), System.Data.SqlDbType.NVarChar, ScopeParameters.ValueOf(scope, key))
            {
                Size = -1,
                Sensitive = true,
            }),
        ];
        try
        {
            var described = await executor.DescribeAsync(run.Caller.Tenant, text, parameters, run.RunId.Value, ct);
            if (described.ErrorNumber == NoPlanError && text != scoped.Text)
            {
                // The statement itself needs a loop join, for example two distinct counts without a grouping.
                (text, log) = (scoped.Text, log with { ObjectOrSql = scoped.Text, Sql = scoped.Text });
                described = await executor.DescribeAsync(run.Caller.Tenant, text, parameters, run.RunId.Value, ct);
            }

            tried = tried with { DryRunResultJson = DryRunJson(described) };
            if (FindProblem(described) is { } problem)
            {
                return await RejectAsync(problem, log with { Attempt = tried, Parameters = parameters, SqlError = described.ErrorNumber });
            }
        }
        catch (QueryFailedException ex)
        {
            return await RejectAsync(ToFailure(ex), log with { Attempt = tried, Parameters = parameters, SqlError = ex.SqlError });
        }
        catch (Exception ex) when (ex is TenantDbUnavailableException or OperationCanceledException)
        {
            await executor.LogRejectedAsync(log with
            {
                Attempt = tried,
                Parameters = parameters,
                ErrorCode = ex is OperationCanceledException ? "CANCELLED" : TenantDbUnavailableException.ErrorCode,
                Elapsed = time.GetElapsedTime(started),
            });
            throw;
        }

        try
        {
            StoredResult stored;
            try
            {
                stored = await ExecuteAsync(text);
            }
            catch (QueryFailedException ex) when (ex.SqlError == NoPlanError && text != scoped.Text)
            {
                stored = await ExecuteAsync(scoped.Text);
            }

            return new(accepted.Accepted.Text, stored, null);
        }
        catch (QueryFailedException ex)
        {
            return new(null, null, ToFailure(ex)); // the executor has written the log row
        }

        Task<StoredResult> ExecuteAsync(string statement) => executor.ExecuteAsync(
            new(run, 3, purpose, statement, parameters) { Attempt = tried }, new Tier3Shaper(accepted!.Accepted!.ReadsPersonalData, Tier3Shaper.KindsOf(accepted.Accepted.Views, views)), ct);

        async Task<Tier3Outcome> RejectAsync(Tier3Failure reason, QueryExecution row)
        {
            LogRejected(run.RunId.Value, attempt, reason.Code, reason.RuleFamilies);
            await executor.LogRejectedAsync(row with { ErrorCode = reason.Code, Elapsed = time.GetElapsedTime(started) });
            return new(null, null, reason);
        }
    }

    private (GuardResult? Result, ScopedSql? Sql, Tier3Failure? Failure) Guard(string sql, QueryPurpose purpose, HierarchyScope scope)
    {
        using var span = AgentTelemetry.Source.StartActivity("sql.guard");
        var result = guard.Check(sql, GuardProfile.Tier3);
        ScopedSql? scoped = null;
        Tier3Failure? failure = null;
        if (result.SyntaxError is { } problem)
        {
            failure = Tier3Errors.Syntax(problem);
        }
        else if (result.Accepted is null)
        {
            failure = Tier3Errors.Violation(result.Violations);
        }
        else
        {
            (scoped, var violation) = guard.Prepare(result.Accepted, options.CapOf(purpose), scope);
            failure = violation is null ? null : Tier3Errors.Violation([violation]);
        }

        foreach (var rule in failure?.Rules.Select(SqlRules.Family).Distinct() ?? [])
        {
            metrics.GuardRejected(rule);
        }

        span?.SetTag("colorfly.sql.nodes", result.Metrics.Nodes);
        span?.SetTag("colorfly.sql.rules", failure?.RuleFamilies);
        span?.SetStatus(failure is null ? ActivityStatusCode.Ok : ActivityStatusCode.Error);
        return (result, scoped, failure);
    }

    /// <summary>Only when every view of the statement is marked <c>no_loop_joins</c>; the others need loops.</summary>
    private bool MayForbidLoopJoins(IReadOnlyList<string> read) =>
        read.Count > 0 && read.All(name => views.Find(name) is { NoLoopJoins: true });

    private static Tier3Failure? FindProblem(DescribeResult described)
    {
        if (described.ErrorNumber is { } number)
        {
            return new(Tier3Errors.DryRun, $"SQL error {number}: {described.ErrorMessage}", [Tier3Errors.DryRun]);
        }

        var columns = described.Columns;
        var problem = columns switch
        {
            { Count: 0 or > MaxColumns } => $"The result must have 1 to {MaxColumns} columns.",
            _ when columns.Any(column => string.IsNullOrWhiteSpace(column.Name)) => "Give every column of the result a name with AS.",
            _ when columns.DistinctBy(column => column.Name, StringComparer.OrdinalIgnoreCase).Count() != columns.Count =>
                "Two columns of the result have the same name. Give every column a different name with AS.",
            _ when columns.FirstOrDefault(column => ResultTypes.Of(column.SqlType) is null) is { } other =>
                $"Column {other.Name} has the type {other.SqlType}, which cannot be shown. Leave it out or convert it.",
            _ => null,
        };
        return problem is null ? null : new(Tier3Errors.DryRun, problem, [Tier3Errors.DryRun]);
    }

    private static Tier3Failure ToFailure(QueryFailedException exception)
    {
        var code = exception.Failure is QueryFailure.Timeout or QueryFailure.CostLimit ? QueryNames.Of(exception.Failure) : "EXEC_ERROR";
        return new(code, exception.Message, [code]);
    }

    private string GuardJson(Tier3Failure? failure, GuardMetrics? size)
    {
        var json = new JsonObject
        {
            ["accepted"] = failure is null,
            ["guardVersion"] = guard.Policy.Version,
            ["metrics"] = JsonSerializer.SerializeToNode(size, QuerySpecJson.Options),
        };
        if (failure is not null)
        {
            json["code"] = failure.Code;
            json["message"] = failure.Message;
            foreach (var (name, value) in failure.Details)
            {
                json[name] = value?.DeepClone();
            }
        }

        return json.ToJsonString(QuerySpecJson.Options);
    }

    private static string DryRunJson(DescribeResult described) => JsonSerializer.Serialize(
        new { columns = described.Columns, errorNumber = described.ErrorNumber, message = described.ErrorMessage }, QuerySpecJson.Options);

    /// <summary>Only when the statement reached the scope, or was rejected because of it.</summary>
    private async Task AuditScopeAsync(RunContext run, GuardedSql? accepted, ScopedSql? scoped, Tier3Failure? failure)
    {
        if (scoped is null && failure?.Rules.Contains(SqlRules.ScopeRewriteFailed) != true)
        {
            return;
        }

        try
        {
            await audit.WriteEventAsync(
                new("security.scope_rewrite", run.Caller.UserId, scoped is null ? AuditOutcome.Failed : AuditOutcome.Succeeded)
                {
                    TenantId = run.Caller.TenantId,
                    RunId = run.RunId.Value,
                    Payload = new Dictionary<string, object?>
                    {
                        ["outcome"] = scoped switch { null => "rejected", { FilteredTables: > 0 } => "filtered", _ => run.Scope!.All ? "all_rows" : "no_scoped_view" },
                        ["views"] = accepted?.Views,
                        ["filteredTables"] = scoped?.FilteredTables,
                        ["scopeFingerprint"] = run.Scope!.Fingerprint,
                    },
                },
                CancellationToken.None);
        }
        catch (AuditWriteException ex)
        {
            LogAuditFailed(run.RunId.Value, ex.Message);
        }
    }

    [LoggerMessage(EventId = 6010, EventName = "sql.tier3_rejected", Level = LogLevel.Information, Message = "SQL of the model in run {RunId}, attempt {Attempt}: {Code} {Rules}")]
    private partial void LogRejected(string runId, int attempt, string code, string rules);

    [LoggerMessage(EventId = 6011, EventName = "sql.audit_failed", Level = LogLevel.Error, Message = "The scope rewrite of run {RunId} is missing in the audit trail: {Error}")]
    private partial void LogAuditFailed(string runId, string error);
}

/// <param name="Sql">The accepted statement without cap and scope, for <see cref="QuerySpec.Sql"/>.</param>
/// <param name="Result">The stored rows.</param>
/// <param name="Failure">Set when there is no result.</param>
internal sealed record Tier3Outcome(string? Sql, StoredResult? Result, Tier3Failure? Failure);
