using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Colorfly.Agent.Core.Queries;
using Colorfly.Agent.Core.Runs;
using Colorfly.Agent.Infrastructure.Runs;
using Microsoft.Extensions.Logging;

namespace Colorfly.Agent.Infrastructure.Queries;

/// <summary>One row of <c>app.query_execution</c> (E07 §6).</summary>
internal sealed record QueryExecution(RunContext Run, int? Tier, QueryPurpose Purpose, string ObjectOrSql, string Sql, DateTimeOffset StartedAt)
{
    public IReadOnlyList<QueryParameter> Parameters { get; init; } = [];

    public Tier3Attempt? Attempt { get; init; }

    public int? CostLimit { get; init; }

    public int? Rows { get; init; }

    public bool? Truncated { get; init; }

    public TimeSpan Elapsed { get; init; }

    /// <summary>Null when the query succeeded.</summary>
    public string? ErrorCode { get; init; }

    public int? SqlError { get; init; }
}

/// <summary>Writes the execution log. A failure is logged and does not stop the run: the answer is already there.</summary>
internal sealed partial class QueryExecutionStore(AgentDatabase database, ILogger<QueryExecutionStore> logger)
{
    private const string Hidden = "[sensitive]";

    private const int MaxValueLength = 1_000;

    /// <summary>A cancelled run may not wait long for the log; the row is still written in the background.</summary>
    private static readonly TimeSpan WaitWhenCancelled = TimeSpan.FromMilliseconds(250);

    public async Task AddAsync(QueryExecution execution)
    {
        var writing = WriteAsync(execution);
        await (execution.ErrorCode == "CANCELLED" ? Task.WhenAny(writing, Task.Delay(WaitWhenCancelled)) : writing);
    }

    private async Task WriteAsync(QueryExecution execution)
    {
        try
        {
            var rows = await database.UseAsync(
                execution.Run.Caller,
                async connection =>
                {
                    await using var command = AgentDatabase.Command(connection, null, execution.Run.Caller,
                        """
                        INSERT INTO app.query_execution
                            (exec_id, run_id, tenant_id, tier, purpose, attempt_no, object_or_sql, raw_sql, sql_sha256, params_json,
                             guard_result_json, dry_run_result_json, cost_limit, rows, truncated, duration_ms, error_code, sql_error_number,
                             scope_fingerprint, started_at)
                        SELECT @id, run_id, tenant_id, @tier, @purpose, @attempt, @object, @raw, @hash, @params,
                             @guard, @dryRun, @cost, @rows, @truncated, @duration, @error, @sqlError, @scope, @started
                        FROM app.run WHERE run_id = @run AND tenant_id = @tenant AND user_id = @user;
                        """);
                    command.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = Guid.CreateVersion7(execution.StartedAt);
                    AgentDatabase.AddText(command, "@run", 64, execution.Run.RunId.Value);
                    AgentDatabase.AddInt(command, "@tier", execution.Tier);
                    AgentDatabase.AddAnsi(command, "@purpose", 10, QueryNames.Of(execution.Purpose));
                    AgentDatabase.AddInt(command, "@attempt", execution.Attempt?.Number ?? 1);
                    AgentDatabase.AddText(command, "@object", -1, execution.ObjectOrSql);
                    AgentDatabase.AddText(command, "@raw", -1, execution.Attempt?.RawSql);
                    AgentDatabase.AddAnsi(command, "@hash", 64, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(execution.Sql))));
                    AgentDatabase.AddText(command, "@params", -1, ToJson(execution.Parameters));
                    AgentDatabase.AddText(command, "@guard", -1, execution.Attempt?.GuardResultJson);
                    AgentDatabase.AddText(command, "@dryRun", -1, execution.Attempt?.DryRunResultJson);
                    AgentDatabase.AddInt(command, "@cost", execution.CostLimit);
                    AgentDatabase.AddInt(command, "@rows", execution.Rows);
                    command.Parameters.Add("@truncated", SqlDbType.Bit).Value = (object?)execution.Truncated ?? DBNull.Value;
                    AgentDatabase.AddInt(command, "@duration", (int)Math.Min(int.MaxValue, execution.Elapsed.TotalMilliseconds));
                    AgentDatabase.AddAnsi(command, "@error", 40, execution.ErrorCode);
                    AgentDatabase.AddInt(command, "@sqlError", execution.SqlError);
                    AgentDatabase.AddAnsi(command, "@scope", 64, execution.Run.Scope?.Fingerprint);
                    AgentDatabase.AddTime(command, "@started", execution.StartedAt);
                    return await command.ExecuteNonQueryAsync();
                },
                CancellationToken.None);
            if (rows == 0)
            {
                LogNotWritten(execution.Run.RunId.Value, "the run does not exist");
            }
        }
        catch (Exception ex)
        {
            LogNotWritten(execution.Run.RunId.Value, ex is RunStoreException ? ex.Message : ex.GetType().Name);
        }
    }

    /// <summary>Names and values; personal data and the codes of the row scope never get here.</summary>
    private static string ToJson(IReadOnlyList<QueryParameter> parameters) => JsonSerializer.Serialize(parameters.ToDictionary(
        parameter => parameter.Name,
        parameter => parameter switch
        {
            { Sensitive: true } => Hidden,
            { Value: string { Length: > MaxValueLength } text } => text[..MaxValueLength] + "...",
            { Value: null or DBNull } => null,
            { Value: string or bool or int or long or short or byte or decimal } => parameter.Value,
            { Value: IFormattable value } => value.ToString(null, System.Globalization.CultureInfo.InvariantCulture),
            _ => parameter.Value.GetType().Name,
        }));

    [LoggerMessage(EventId = 6001, EventName = "sql.execution_log_failed", Level = LogLevel.Error, Message = "A query of run {RunId} is missing in the execution log: {Error}")]
    private partial void LogNotWritten(string runId, string error);
}
