using System.Data;
using System.Text.Json;
using Colorfly.Agent.Core.Audit;
using Colorfly.Agent.Core.Jobs;
using Colorfly.Agent.Core.Runs;
using Colorfly.Agent.Core.Tenancy;
using Colorfly.Agent.Eval.Golden;
using Colorfly.Agent.Eval.Scoring;
using Colorfly.Agent.Infrastructure.Runs;
using Microsoft.Data.SqlClient;
using static Colorfly.Agent.Infrastructure.Runs.AgentDatabase;

namespace Colorfly.Agent.Eval.Running;

/// <inheritdoc cref="IEvalRunStore"/>
/// <remarks>
/// The harness is admin work (E08): a new run is written on a connection bound to its tenant; reading or changing a run by id, the
/// baseline of a set and the cost of past runs of every tenant take the system connection of the named job <see cref="SystemJob.EvalRuns"/>.
/// </remarks>
internal sealed class EvalRunStore(AgentDatabase database, IAuditLog audit, TimeProvider time) : IEvalRunStore
{
    private static readonly SystemJob Job = SystemJob.EvalRuns;

    /// <summary>A process that works on a run shows that it is alive three times a minute.</summary>
    private const int LostAfterSeconds = 120;

    private const string Columns =
        """
        eval_run_id, set_version, tenant_id, model, repetitions, gate, filter_json, status, stop_reason, gate_result, metrics_json, cost_usd,
        max_cost_usd, baseline_run_id, triggered_by, started_at, finished_at, accepted_at, accepted_by, is_baseline
        """;

    public Task<bool> StartAsync(EvalRunResult run, TenantContext tenant, string instance, CancellationToken ct) => UseAsync(
        AgentDbScope.Tenant(tenant.TenantId),
        async connection =>
        {
            // First the runs whose process has gone: they would keep the tenant for ever.
            await using var command = new SqlCommand(
                """
                SET XACT_ABORT ON;
                BEGIN TRANSACTION;
                UPDATE r SET status = 'Error', stop_reason = 'lost', gate_result = 'NotEvaluated', finished_at = @now
                FROM app.eval_run AS r WITH (UPDLOCK, HOLDLOCK)
                WHERE r.tenant_id = @tenant AND r.status = 'Running' AND r.started_at < @lost
                    AND NOT EXISTS (SELECT 1 FROM app.agent_instance AS i WHERE i.instance_id = r.instance_id AND i.last_seen >= @lost);

                INSERT INTO app.eval_run
                    (eval_run_id, set_version, set_sha256, tenant_id, model, git_sha, prompt_version, tool_version, catalogue_version, repetitions, gate,
                     filter_json, max_cost_usd, status, stop_reason, gate_result, triggered_by, instance_id, started_at, finished_at)
                SELECT @id, @set, @hash, @tenant, @model, @sha, @prompts, @tools, @catalogue, @repetitions, @gate,
                    @filter, @max, @status, @stop, @result, @by, @instance, @started, @finished
                WHERE NOT (@gate = 1 AND @status = 'Running'
                    AND EXISTS (SELECT 1 FROM app.eval_run WITH (UPDLOCK, HOLDLOCK) WHERE tenant_id = @tenant AND status = 'Running' AND gate = 1));
                SELECT @@ROWCOUNT;
                COMMIT;
                """,
                connection);
            AddId(command, "@id", run.EvalRunId);
            AddId(command, "@tenant", tenant.TenantId);
            AddText(command, "@set", 40, run.SetVersion);
            AddAnsi(command, "@hash", 64, run.SetSha256);
            AddAnsi(command, "@model", 40, run.Versions.Model);
            AddAnsi(command, "@sha", 40, run.Versions.BuildSha);
            AddAnsi(command, "@prompts", 64, run.Versions.PromptVersion);
            AddAnsi(command, "@tools", 64, run.Versions.ToolVersion);
            AddAnsi(command, "@catalogue", 64, run.Versions.CatalogueVersion);
            AddInt(command, "@repetitions", run.Repetitions);
            AddBit(command, "@gate", run.Gate);
            AddText(command, "@filter", -1, run.Filter.IsPartial ? JsonSerializer.Serialize(run.Filter, GoldenSetStore.Json) : null);
            command.Parameters.Add(new SqlParameter("@max", SqlDbType.Decimal) { Precision = 10, Scale = 2, Value = run.MaxCostUsd });
            AddAnsi(command, "@status", 12, run.Status.ToString());
            AddAnsi(command, "@stop", 20, run.StopReason);
            AddAnsi(command, "@result", 12, run.Status == EvalRunStatus.Running ? null : run.GateResult.ToString());
            AddText(command, "@by", 128, run.StartedBy);
            AddAnsi(command, "@instance", 64, instance);
            AddTime(command, "@started", run.StartedAt);
            command.Parameters.Add(new SqlParameter("@finished", SqlDbType.DateTime2) { Scale = 3, Value = (object?)run.FinishedAt?.UtcDateTime ?? DBNull.Value });
            AddTime(command, "@now", time.GetUtcNow());
            AddTime(command, "@lost", time.GetUtcNow().AddSeconds(-LostAfterSeconds));
            return await command.ExecuteScalarAsync(ct) is 1;
        },
        ct);

    public Task AddAnswerAsync(Guid evalRunId, EvalAnswer answer, CancellationToken ct) => UseAsync(
        Job,
        async connection =>
        {
            await using var command = new SqlCommand(
                """
                INSERT INTO app.eval_result
                    (eval_run_id, question_id, repetition, outcome, error_code, infra_error, actual_tier, tier_match, passed, failure_reason, diff_summary,
                     tokens_in, tokens_cache_read, tokens_cache_write, tokens_out, cost_usd, first_text_ms, total_ms, run_id)
                VALUES (@id, @question, @repetition, @outcome, @error, @infra, @tier, @match, @passed, @reason, @diff,
                    @in, @read, @write, @out, @cost, @first, @total, @run);
                """,
                connection);
            AddId(command, "@id", evalRunId);
            AddText(command, "@question", 40, answer.QuestionId);
            AddInt(command, "@repetition", answer.Repetition);
            AddAnsi(command, "@outcome", 12, answer.Outcome);
            AddAnsi(command, "@error", 40, answer.ErrorCode);
            AddBit(command, "@infra", answer.IsInfraError);
            AddInt(command, "@tier", answer.ActualTier);
            command.Parameters.Add("@match", SqlDbType.Bit).Value = (object?)answer.TierMatch ?? DBNull.Value;
            AddBit(command, "@passed", answer.Passed);
            AddAnsi(command, "@reason", 24, answer.FailureReason);
            AddText(command, "@diff", 2_000, answer.Difference is { Length: > 2_000 } text ? text[..2_000] : answer.Difference);
            AddInt(command, "@in", answer.TokensIn);
            AddInt(command, "@read", answer.TokensCacheRead);
            AddInt(command, "@write", answer.TokensCacheWrite);
            AddInt(command, "@out", answer.TokensOut);
            command.Parameters.Add(new SqlParameter("@cost", SqlDbType.Decimal) { Precision = 10, Scale = 5, Value = answer.CostUsd });
            AddInt(command, "@first", answer.FirstTextMs);
            AddInt(command, "@total", answer.TotalMs);
            AddText(command, "@run", 64, answer.RunId);
            return await command.ExecuteNonQueryAsync(ct);
        },
        ct);

    public Task FinishAsync(EvalRunResult run, CancellationToken ct) => UseAsync(
        Job,
        async connection =>
        {
            await using var command = new SqlCommand(
                """
                UPDATE app.eval_run
                SET status = @status, stop_reason = @stop, gate_result = @result, metrics_json = @metrics, cost_usd = @cost, baseline_run_id = @baseline,
                    finished_at = @finished
                WHERE eval_run_id = @id;
                """,
                connection);
            AddId(command, "@id", run.EvalRunId);
            AddAnsi(command, "@status", 12, run.Status.ToString());
            AddAnsi(command, "@stop", 20, run.StopReason);
            AddAnsi(command, "@result", 12, run.GateResult.ToString());
            AddText(command, "@metrics", -1, run.Metrics is null
                ? null
                : JsonSerializer.Serialize(new { run.Metrics, run.Decision, run.Baseline, run.Thresholds, run.Problems, run.NotReached }, GoldenSetStore.Json));
            command.Parameters.Add(new SqlParameter("@cost", SqlDbType.Decimal) { Precision = 12, Scale = 6, Value = run.Metrics?.TotalCostUsd ?? 0 });
            command.Parameters.Add("@baseline", SqlDbType.UniqueIdentifier).Value = (object?)run.Baseline.BaselineRunId ?? DBNull.Value;
            AddTime(command, "@finished", run.FinishedAt ?? time.GetUtcNow());
            return await command.ExecuteNonQueryAsync(ct);
        },
        ct);

    public Task<IReadOnlyList<EvalRunRow>> ListAsync(Guid? tenantId, int limit, CancellationToken ct) => UseAsync(
        tenantId is { } one ? AgentDbScope.Tenant(one) : Job,
        connection => ReadRunsAsync(
            connection,
            $"SELECT TOP (@limit) {Columns} FROM app.eval_run WHERE @tenant IS NULL OR tenant_id = @tenant ORDER BY started_at DESC;",
            command =>
            {
                AddInt(command, "@limit", limit);
                command.Parameters.Add("@tenant", SqlDbType.UniqueIdentifier).Value = (object?)tenantId ?? DBNull.Value;
            },
            ct),
        ct);

    public Task<EvalRunRow?> GetAsync(Guid evalRunId, CancellationToken ct) => UseAsync(
        Job,
        async connection => await ReadRunsAsync(
            connection, $"SELECT {Columns} FROM app.eval_run WHERE eval_run_id = @id;", command => AddId(command, "@id", evalRunId), ct) is [var run] ? run : null,
        ct);

    public Task<IReadOnlyList<EvalAnswer>> GetAnswersAsync(Guid evalRunId, CancellationToken ct) => UseAsync<IReadOnlyList<EvalAnswer>>(
        Job,
        async connection =>
        {
            await using var command = new SqlCommand(
                """
                SELECT question_id, repetition, outcome, error_code, infra_error, actual_tier, tier_match, passed, failure_reason, diff_summary,
                    tokens_in, tokens_cache_read, tokens_cache_write, tokens_out, cost_usd, first_text_ms, total_ms, run_id
                FROM app.eval_result WHERE eval_run_id = @id ORDER BY question_id, repetition;
                """,
                connection);
            AddId(command, "@id", evalRunId);
            await using var reader = await command.ExecuteReaderAsync(ct);
            var answers = new List<EvalAnswer>();
            while (await reader.ReadAsync(ct))
            {
                answers.Add(new(reader.GetString(0), reader.GetByte(1), reader.GetString(2))
                {
                    ErrorCode = reader.IsDBNull(3) ? null : reader.GetString(3),
                    IsInfraError = reader.GetBoolean(4),
                    ActualTier = reader.IsDBNull(5) ? null : reader.GetByte(5),
                    TierMatch = reader.IsDBNull(6) ? null : reader.GetBoolean(6),
                    Passed = reader.GetBoolean(7),
                    FailureReason = reader.IsDBNull(8) ? null : reader.GetString(8),
                    Difference = reader.IsDBNull(9) ? null : reader.GetString(9),
                    TokensIn = reader.GetInt32(10),
                    TokensCacheRead = reader.GetInt32(11),
                    TokensCacheWrite = reader.GetInt32(12),
                    TokensOut = reader.GetInt32(13),
                    CostUsd = reader.GetDecimal(14),
                    FirstTextMs = reader.IsDBNull(15) ? null : reader.GetInt32(15),
                    TotalMs = reader.GetInt32(16),
                    RunId = reader.IsDBNull(17) ? null : reader.GetString(17),
                });
            }

            return answers;
        },
        ct);

    public Task<EvalRunRow?> FindBaselineAsync(string setVersion, CancellationToken ct) => UseAsync(
        Job,
        async connection => await ReadRunsAsync(
            connection,
            $"SELECT TOP (1) {Columns} FROM app.eval_run WHERE is_baseline = 1 ORDER BY CASE WHEN set_version = @set THEN 0 ELSE 1 END, accepted_at DESC;",
            command => AddText(command, "@set", 40, setVersion),
            ct) is [var run] ? run : null,
        ct);

    public async Task<EvalRunRow> AcceptAsync(Guid evalRunId, Actor actor, CancellationToken ct)
    {
        var run = await GetAsync(evalRunId, ct) ?? throw new TenantAdminException(TenantAdminError.NotFound, "There is no evaluation with this id.");
        if (run.FilterJson is not null)
        {
            throw EvalFilter.Invalid("--run", "partial_set: a run of a part of the set (--tags, --ids or --limit) cannot be the baseline");
        }

        if (run is not { Status: nameof(EvalRunStatus.Completed), GateResult: nameof(GateResult.Passed), Gate: true } || run.Model == EvalVersions.StandIn)
        {
            throw EvalFilter.Invalid("--run", "not_passed: only a completed run that passed the gate with the real model can be accepted");
        }

        if (run.IsBaseline)
        {
            return run;
        }

        await UseAsync(
            Job,
            async connection =>
            {
                await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(ct);
                await using var command = new SqlCommand(
                    """
                    UPDATE app.eval_run SET is_baseline = 0 WHERE set_version = @set AND is_baseline = 1;
                    UPDATE app.eval_run SET is_baseline = 1, accepted_at = @now, accepted_by = @by WHERE eval_run_id = @id;
                    """,
                    connection,
                    transaction);
                AddId(command, "@id", evalRunId);
                AddText(command, "@set", 40, run.SetVersion);
                AddText(command, "@by", 128, actor.Name);
                AddTime(command, "@now", time.GetUtcNow());
                await command.ExecuteNonQueryAsync(ct);
                await audit.WriteEventAsync(
                    new("eval.run.accepted", actor.Name, AuditOutcome.Succeeded)
                    {
                        TenantId = run.TenantId,
                        Payload = new Dictionary<string, object?> { ["osUser"] = actor.OsUser, ["evalRunId"] = evalRunId, ["setVersion"] = run.SetVersion },
                    },
                    CancellationToken.None);
                await transaction.CommitAsync(CancellationToken.None);
                return true;
            },
            ct);
        return (await GetAsync(evalRunId, ct))!;
    }

    public Task<CostEstimate?> EstimateAsync(string model, CancellationToken ct) => UseAsync(
        Job,
        async connection =>
        {
            await using var command = new SqlCommand(
                """
                SELECT COUNT(*), AVG(cost), MAX(high)
                FROM (
                    SELECT cost, PERCENTILE_CONT(0.9) WITHIN GROUP (ORDER BY cost) OVER () AS high
                    FROM (SELECT SUM(cost_usd) AS cost FROM app.llm_call WHERE model_canonical_id = @model AND purpose <> 'summary' GROUP BY run_id HAVING SUM(cost_usd) > 0) AS runs
                ) AS costs;
                """,
                connection);
            AddAnsi(command, "@model", 40, model);
            await using var reader = await command.ExecuteReaderAsync(ct);
            return await reader.ReadAsync(ct) && reader.GetInt32(0) is > 0 and var runs
                ? new CostEstimate(runs, reader.GetDecimal(1), (decimal)reader.GetDouble(2))
                : null;
        },
        ct);

    private static void AddId(SqlCommand command, string name, Guid id) => command.Parameters.Add(name, SqlDbType.UniqueIdentifier).Value = id;

    private static async Task<IReadOnlyList<EvalRunRow>> ReadRunsAsync(SqlConnection connection, string sql, Action<SqlCommand> addParameters, CancellationToken ct)
    {
#pragma warning disable CA2100 // Every caller passes a constant text.
        await using var command = new SqlCommand(sql, connection);
#pragma warning restore CA2100
        addParameters(command);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var runs = new List<EvalRunRow>();
        while (await reader.ReadAsync(ct))
        {
            runs.Add(new(
                reader.GetGuid(0), reader.GetString(1), reader.GetGuid(2), reader.GetString(3), reader.GetByte(4), reader.GetBoolean(5), Text(6), reader.GetString(7),
                Text(8), Text(9), Text(10), reader.GetDecimal(11), reader.IsDBNull(12) ? null : reader.GetDecimal(12), reader.IsDBNull(13) ? null : reader.GetGuid(13),
                reader.GetString(14), Time(15)!.Value, Time(16), Time(17), Text(18), reader.GetBoolean(19)));
        }

        return runs;

        string? Text(int column) => reader.IsDBNull(column) ? null : reader.GetString(column);

        DateTimeOffset? Time(int column) => reader.IsDBNull(column) ? null : new DateTimeOffset(reader.GetDateTime(column), TimeSpan.Zero);
    }

    private async Task<T> UseAsync<T>(AgentDbScope scope, Func<SqlConnection, Task<T>> action, CancellationToken ct)
    {
        try
        {
            return await database.UseAsync(scope, action, ct);
        }
        catch (AuditWriteException ex)
        {
            throw new TenantAdminException(TenantAdminError.AuditUnavailable, ex.Message);
        }
        catch (RunStoreException ex)
        {
            throw new TenantAdminException(TenantAdminError.RegistryUnavailable, ex.Message);
        }
    }
}
