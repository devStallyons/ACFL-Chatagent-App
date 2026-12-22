using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using Colorfly.Agent.Core.Queries;
using Colorfly.Agent.Core.Results;
using Colorfly.Agent.Core.Tenancy;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Colorfly.Agent.Infrastructure.Queries;

/// <summary>Runs all queries of the tools (E07 §3.1) and writes one row of the execution log for each.</summary>
internal sealed partial class TenantQueryExecutor(
    TenantQueryRunner runner,
    IResultStore results,
    QueryExecutionStore executions,
    QueryMetrics metrics,
    IOptions<QueryOptions> options,
    TimeProvider time,
    ILogger<TenantQueryExecutor> logger) : ITenantQueryExecutor
{
    private const string DescribeSql =
        """
        SELECT error_number, error_message, name, system_type_name
        FROM sys.dm_exec_describe_first_result_set(@tsql, @params, 0)
        ORDER BY column_ordinal;
        """;

    private readonly QueryOptions options = options.Value;

    public Task<StoredResult> ExecuteAsync(QueryRequest request, IRowShaper shaper, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(shaper);
        if (request.Purpose is QueryPurpose.Lookup or QueryPurpose.Validate)
        {
            throw new ArgumentException("This purpose stores no rows.", nameof(request));
        }

        var cap = options.CapOf(request.Purpose);
        return RunAsync(
            request,
            async query =>
            {
                var columns = shaper.Start(query.Columns);
                var stored = await results.SaveAsync(request.Run, columns, ReadAsync(query, shaper, request.Limit ?? int.MaxValue, ct), cap, ct);
                return (stored, stored.ModelView.RowCount, stored.ModelView.Truncated);
            },
            ct);
    }

    public Task<IReadOnlyList<object?[]>> LookupAsync(QueryRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Purpose != QueryPurpose.Lookup)
        {
            throw new ArgumentException("A lookup needs the purpose of a lookup.", nameof(request));
        }

        var cap = Math.Min(request.Limit ?? int.MaxValue, options.CapOf(request.Purpose));
        return RunAsync(
            request,
            async query =>
            {
                var rows = new List<object?[]>();
                while (rows.Count < cap && await query.NextAsync() is { } row)
                {
                    rows.Add(row);
                }

                return ((IReadOnlyList<object?[]>)rows, rows.Count, false);
            },
            ct);
    }

    public Task<DescribeResult> DescribeAsync(TenantContext tenant, string sql, CancellationToken ct) => DescribeAsync(tenant, sql, [], null, ct);

    /// <param name="tenant">The tenant.</param>
    /// <param name="sql">The statement.</param>
    /// <param name="parameters">Parameters the statement uses; the server gets only their names and types.</param>
    /// <param name="runId">For the audit trail.</param>
    /// <param name="ct">Cancels the call.</param>
    public async Task<DescribeResult> DescribeAsync(
        TenantContext tenant, string sql, IReadOnlyList<QueryParameter> parameters, string? runId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(tenant);
        var declaration = string.Join(", ", parameters.Select(Declare));
        using var span = TenantQueryRunner.StartSpan(tenant, null, QueryPurpose.Validate);
        try
        {
            await using var query = await runner.StartAsync(
                tenant,
                DescribeSql,
                [
                    new("@tsql", System.Data.SqlDbType.NVarChar, sql) { Size = -1 },
                    new("@params", System.Data.SqlDbType.NVarChar, declaration.Length > 0 ? declaration : null) { Size = -1 },
                ],
                0,
                TimeSpan.FromSeconds(options.DescribeTimeoutSeconds),
                ct);
            var columns = new List<DatabaseColumn>();
            while (await query.NextAsync() is { } row)
            {
                if (row[0] is int number)
                {
                    var message = row[1] as string ?? "";
                    if (QueryErrors.KindOf(number) == QueryFailure.PermissionDenied)
                    {
                        await AlertDeniedAsync(tenant, runId, runId is null ? null : 3, number, QueryErrors.DeniedObject(message));
                    }

                    return new([], number, QueryErrors.Sanitise(message, query.Connection));
                }

                columns.Add(new(row[2] as string ?? "", row[3] as string ?? ""));
            }

            return new(columns, null, null);
        }
        catch (PermissionDeniedException ex)
        {
            await AlertDeniedAsync(tenant, runId, null, ex.Failure.SqlError, ex.ObjectName);
            throw ex.Failure;
        }
    }

    /// <summary>Writes the log row of an attempt of the model that did not reach the execution.</summary>
    public Task LogRejectedAsync(QueryExecution execution) => executions.AddAsync(execution);

    private async Task<T> RunAsync<T>(QueryRequest request, Func<TenantQuery, Task<(T Result, int Rows, bool Truncated)>> read, CancellationToken ct)
    {
        var tenant = request.Run.Caller.Tenant;
        var costLimit = request.Tier == 3 ? options.Tier3.CostLimit : 0;
        var execution = new QueryExecution(
            request.Run, request.Tier, request.Purpose, request.ReportId ?? request.CommandText, request.CommandText, time.GetUtcNow())
        {
            Parameters = request.Parameters,
            Attempt = request.Attempt,
            CostLimit = costLimit,
        };
        var started = time.GetTimestamp();
        using var span = TenantQueryRunner.StartSpan(tenant, request.Tier, request.Purpose);
        try
        {
            T result;
            await using (var query = await runner.StartAsync(tenant, request.CommandText, request.Parameters, costLimit, options.TimeoutOf(request), ct))
            {
                (result, var rows, var truncated) = await read(query);
                execution = execution with { Rows = rows, Truncated = truncated };
            }

            span?.SetTag("colorfly.rows", execution.Rows);
            span?.SetTag("colorfly.truncated", execution.Truncated);
            return result;
        }
        catch (Exception ex)
        {
            var (code, error) = ex switch
            {
                OperationCanceledException => ("CANCELLED", ex),
                TenantDbUnavailableException => (TenantDbUnavailableException.ErrorCode, ex),
                PermissionDeniedException denied => (QueryNames.Of(QueryFailure.PermissionDenied), denied.Failure),
                QueryFailedException failure => (QueryNames.Of(failure.Failure), failure),

                // A row does not fit the declared columns: that is for the author of the report, or for the model.
                ArgumentException => (QueryNames.Of(QueryFailure.Drift), QueryErrors.Failure(request.Tier == 3 ? QueryFailure.Sql : QueryFailure.Drift, null)),
                _ => ("INTERNAL", ex),
            };
            execution = execution with { ErrorCode = code, SqlError = (error as QueryFailedException)?.SqlError };
            span?.SetStatus(ActivityStatusCode.Error, code);
            await ReportAsync(request, ex, error);
            if (ReferenceEquals(error, ex))
            {
                throw;
            }

            throw error;
        }
        finally
        {
            execution = execution with { Elapsed = time.GetElapsedTime(started) };
            metrics.Ended(tenant.TenantId, request.Purpose, request.Tier, execution.Elapsed, execution.ErrorCode);
            await executions.AddAsync(execution);
        }
    }

    private async Task ReportAsync(QueryRequest request, Exception exception, Exception error)
    {
        if (error is not QueryFailedException failure)
        {
            return;
        }

        var (tenant, runId) = (request.Run.Caller.Tenant, request.Run.RunId.Value);
        LogFailed(runId, request.Tier ?? 0, QueryNames.Of(failure.Failure), failure.SqlError ?? 0);
        if (exception is PermissionDeniedException denied)
        {
            await AlertDeniedAsync(tenant, runId, request.Tier, failure.SqlError, denied.ObjectName);
        }
        else if (request.Tier != 3 && failure.Failure is QueryFailure.Drift or QueryFailure.Sql)
        {
            await runner.AlertAsync("catalogue.drift", tenant, runId, new()
            {
                ["reportId"] = request.ReportId,
                ["tier"] = request.Tier,
                ["sqlError"] = failure.SqlError,
            });
        }
    }

    private Task AlertDeniedAsync(TenantContext tenant, string? runId, int? tier, int? number, string? name) =>
        runner.AlertAsync("sql.permission_denied", tenant, runId, new() { ["object"] = name, ["tier"] = tier, ["sqlError"] = number });

    private static async IAsyncEnumerable<object?[]> ReadAsync(
        TenantQuery query, IRowShaper shaper, int limit, [EnumeratorCancellation] CancellationToken ct)
    {
        await using (query) // gives the connection back before the rows are stored
        {
            for (var count = 0; count < limit && await query.NextAsync() is { } row; count++)
            {
                ct.ThrowIfCancellationRequested();
                yield return shaper.Shape(row);
            }
        }
    }

    /// <summary>The parameter as in <c>sp_executesql</c>, for example <c>@p1 decimal(18,2)</c>.</summary>
    private static string Declare(QueryParameter parameter)
    {
        var type = parameter.Type.ToString().ToLowerInvariant();
        var detail = parameter switch
        {
            { Precision: { } precision } => string.Create(CultureInfo.InvariantCulture, $"({precision},{parameter.Scale ?? 0})"),
            { Size: -1 } => "(max)",
            { Size: { } size } => string.Create(CultureInfo.InvariantCulture, $"({size})"),
            _ => "",
        };
        return $"{parameter.Name} {type}{detail}";
    }

    [LoggerMessage(EventId = 6003, EventName = "sql.query_failed", Level = LogLevel.Warning, Message = "Query of run {RunId} failed in tier {Tier}: {Kind}, SQL error {SqlError}")]
    private partial void LogFailed(string runId, int tier, string kind, int sqlError);
}
