using System.Data;
using Colorfly.Agent.Core.Audit;
using Colorfly.Agent.Core.Language;
using Colorfly.Agent.Infrastructure.Privacy;
using Colorfly.Agent.Infrastructure.Runs;
using Microsoft.Data.SqlClient;
using static Colorfly.Agent.Infrastructure.Runs.AgentDatabase;

namespace Colorfly.Agent.Infrastructure.Audit;

/// <summary>
/// Reads <c>audit.audit_run</c> of the agent database. An erased user is shown by the pseudonym in the rows from before the
/// erasure, and a filter by the user id itself finds none of them (BR-SEC-E15-14).
/// </summary>
internal sealed class SqlAuditReader(AgentDatabase database, ErasedUsers erased) : IAuditReader
{
    public async Task<IReadOnlyList<AuditRun>> ReadRunsAsync(AuditRunFilter filter, int limit, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(filter);
        var shownAs = await erased.ShownAsAsync(filter.TenantId, ct);
        var runs = await ReadAsync(filter, limit, ct);
        return [.. runs.Select(run => run with { UserId = shownAs(run.UserId, run.StartedAt) }).Where(run => filter.UserId is null || run.UserId == filter.UserId)];
    }

    private Task<IReadOnlyList<AuditRun>> ReadAsync(AuditRunFilter filter, int limit, CancellationToken ct)
    {
        return database.UseAsync<IReadOnlyList<AuditRun>>(
            filter.TenantId,
            async connection =>
            {
                await using var command = new SqlCommand(
                    """
                    SELECT TOP (@limit)
                        audit_id, run_id, thread_id, user_id, role, user_assertion, client, started_at_utc, ended_at_utc, question_masked,
                        outcome, error_code, end_reason, refusal_category, tier, report_id, metric_spec_json, params_json, final_sql,
                        guard_outcome, guard_reasons_json, dry_run_result, sql_attempts, rows_returned, truncated, stage_durations_json,
                        llm_calls, tokens_in, tokens_cache_read, tokens_cache_write, tokens_out, cost_usd, model_id,
                        catalogue_version, prompt_version, tool_schema_version, build_sha, trace_id, is_eval
                    FROM audit.audit_run
                    WHERE tenant_id = @tenant AND started_at_utc >= @from AND started_at_utc < @to
                        AND (@run IS NULL OR run_id = @run) AND (@user IS NULL OR user_id = @user)
                        AND (@outcome IS NULL OR outcome = @outcome) AND (@error IS NULL OR error_code = @error)
                    ORDER BY started_at_utc DESC
                    OPTION (RECOMPILE);
                    """,
                    connection);
                AddInt(command, "@limit", limit);
                command.Parameters.Add("@tenant", SqlDbType.UniqueIdentifier).Value = filter.TenantId;
                AddTime(command, "@from", IndiaTime.StartOf(filter.From));
                AddTime(command, "@to", IndiaTime.StartOf(filter.To.AddDays(1)));
                AddText(command, "@run", 64, filter.RunId);
                AddText(command, "@user", 128, filter.UserId);
                AddAnsi(command, "@outcome", 12, filter.Outcome);
                AddAnsi(command, "@error", 40, filter.ErrorCode);
                await using var reader = await command.ExecuteReaderAsync(ct);
                var runs = new List<AuditRun>();
                while (await reader.ReadAsync(ct))
                {
                    runs.Add(Read(reader));
                }

                return runs;
            },
            ct);
    }

    private static AuditRun Read(SqlDataReader reader)
    {
        return new()
        {
            AuditId = Text("audit_id")!,
            RunId = Text("run_id")!,
            ThreadId = Text("thread_id")!,
            UserId = Text("user_id")!,
            Role = Text("role")!,
            UserAssertion = Text("user_assertion")!,
            Client = Text("client")!,
            StartedAt = new(reader.GetDateTime("started_at_utc"), TimeSpan.Zero),
            EndedAt = new(reader.GetDateTime("ended_at_utc"), TimeSpan.Zero),
            QuestionMasked = Text("question_masked")!,
            Outcome = Text("outcome")!,
            ErrorCode = Text("error_code"),
            EndReason = Text("end_reason"),
            RefusalCategory = Text("refusal_category"),
            Tier = reader.IsDBNull("tier") ? null : reader.GetByte("tier"),
            ReportId = Text("report_id"),
            MetricSpecJson = Text("metric_spec_json"),
            ParamsJson = Text("params_json"),
            FinalSql = Text("final_sql"),
            GuardOutcome = Text("guard_outcome"),
            GuardReasonsJson = Text("guard_reasons_json"),
            DryRunResult = Text("dry_run_result"),
            SqlAttempts = reader.GetByte("sql_attempts"),
            RowsReturned = reader.IsDBNull("rows_returned") ? null : reader.GetInt32("rows_returned"),
            Truncated = reader.IsDBNull("truncated") ? null : reader.GetBoolean("truncated"),
            StageDurationsJson = Text("stage_durations_json"),
            LlmCalls = reader.GetInt16("llm_calls"),
            TokensIn = reader.GetInt32("tokens_in"),
            TokensCacheRead = reader.GetInt32("tokens_cache_read"),
            TokensCacheWrite = reader.GetInt32("tokens_cache_write"),
            TokensOut = reader.GetInt32("tokens_out"),
            CostUsd = reader.GetDecimal("cost_usd"),
            ModelId = Text("model_id"),
            CatalogueVersion = Text("catalogue_version")!,
            PromptVersion = Text("prompt_version")!,
            ToolSchemaVersion = Text("tool_schema_version")!,
            BuildSha = Text("build_sha")!,
            TraceId = Text("trace_id"),
            IsEval = !reader.IsDBNull("is_eval") && reader.GetBoolean("is_eval"),
        };

        string? Text(string column) => reader.IsDBNull(column) ? null : reader.GetString(column);
    }
}
