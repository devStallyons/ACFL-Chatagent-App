using System.Data;
using System.Globalization;
using System.Text.Json;
using Colorfly.Agent.Core.Audit;
using Colorfly.Agent.Core.Conversations;
using Colorfly.Agent.Core.Runs;
using Colorfly.Agent.Core.Runs.Events;
using Colorfly.Agent.Core.Text;
using Colorfly.Agent.Infrastructure.Runs;
using Microsoft.Data.SqlClient;
using static Colorfly.Agent.Infrastructure.Runs.AgentDatabase;

namespace Colorfly.Agent.Infrastructure.Audit;

/// <content>Records of runs in <c>audit.audit_run</c>.</content>
internal sealed partial class SqlAuditLog
{
    private const int MaxQuestion = 2_000;

    /// <summary>When a write fails, it is tried again this often and as long (E13 §3.1, E1).</summary>
    private const int MoreAttempts = 2;

    // The columns, and the row from the run, its model calls and its transcription. A second record of a run inserts nothing.
    private const string RunColumns = """
        (audit_id, run_id, thread_id, tenant_id, user_id, role, user_assertion, client, started_at_utc, ended_at_utc,
             question_masked, input_mode, transcription_id, tier, catalogue_version, prompt_version, tool_schema_version, build_sha,
             report_id, metric_spec_json, params_json, final_sql, guard_outcome, guard_reasons_json, dry_run_result, sql_attempts,
             rows_returned, truncated, stage_durations_json, llm_calls, tokens_in, tokens_cache_read, tokens_cache_write, tokens_out,
             cost_usd, model_id, outcome, error_code, end_reason, refusal_category, scope_fingerprint, scope_dealer_count, secret_slot,
             instance_id, trace_id, is_eval)
        """;

    private const string RunRow = """
        SELECT @id, r.run_id, r.thread_id, r.tenant_id, r.user_id, r.role, @assertion, r.client, r.started_at, @ended,
             @question, r.input_mode, v.transcription, @tier, @catalogue, @prompt, @tools, @build,
             @report, @spec, @params, @sql, @guard, @reasons, @dryRun, @attempts,
             @rows, @truncated, @stages, c.calls, c.tokens_in, c.tokens_cache_read, c.tokens_cache_write, c.tokens_out,
             c.cost_usd, c.model_id, @outcome, @error, @reason, @refusal, @scope, @dealers, @slot,
             @instance, @trace, r.is_eval
        FROM app.run r
        CROSS APPLY (
            SELECT COUNT(*) AS calls, ISNULL(SUM(input_tokens), 0) AS tokens_in, ISNULL(SUM(cache_read_tokens), 0) AS tokens_cache_read,
                ISNULL(SUM(cache_write_tokens), 0) AS tokens_cache_write, ISNULL(SUM(output_tokens), 0) AS tokens_out,
                ISNULL(SUM(cost_usd), 0) AS cost_usd, MAX(model_canonical_id) AS model_id
            FROM app.llm_call WHERE run_id = r.run_id AND purpose <> 'summary') c
        -- A transcription id only when it is one of the same tenant and user; any other is left out (BR-VOX-E12-08).
        OUTER APPLY (
            SELECT TOP (1) @transcription AS transcription FROM app.voice_transcription
            WHERE transcription_id = TRY_CONVERT(uniqueidentifier, @transcription) AND tenant_id = r.tenant_id AND user_id = r.user_id) v
        WHERE r.run_id = @run AND NOT EXISTS (SELECT 1 FROM audit.audit_run WHERE run_id = @run)
        """;

    private const string InsertRun = $"""
        INSERT INTO audit.audit_run
        {RunColumns}
        {RunRow};

        SELECT audit_id FROM audit.audit_run WHERE run_id = @run;
        """;

    private const string ChainRun = $"""
        {AuditChain.Begin}
        SELECT TOP (0) * INTO #row FROM {AuditChain.Run};
        INSERT INTO #row
        {RunColumns}
        {RunRow};
        {AuditChain.LinkRun}

        SELECT audit_id FROM audit.audit_run WHERE run_id = @run;
        """;

    private static readonly TimeSpan RetryTime = TimeSpan.FromSeconds(2);

    private readonly AgentDatabase database = new(connectionString);

    public async Task<string> WriteRunAsync(AuditRunRecord run, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(run);
        var start = time.GetTimestamp();
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await database.UseAsync(
                    run.TenantId,
                    async connection =>
                    {
                        var facts = await ReadFactsAsync(connection, run, ct);
                        return await InsertAsync(connection, run, facts, ct);
                    },
                    ct);
            }
            catch (RunStoreException ex)
            {
                var pause = TimeSpan.FromMilliseconds(250 * (attempt + 1));
                if (attempt >= MoreAttempts || time.GetElapsedTime(start) + pause > RetryTime)
                {
                    throw new AuditWriteException(ex.Message);
                }

                await Task.Delay(pause, time, ct);
            }
        }
    }

    /// <summary>
    /// The question when the caller does not have it, and the query behind the answer: one of the tier of the answer
    /// before others, one that worked before one that failed, and of these the newest.
    /// </summary>
    private static async Task<RunFacts> ReadFactsAsync(SqlConnection connection, AuditRunRecord run, CancellationToken ct)
    {
        await using var command = new SqlCommand(
            """
            SELECT
                (SELECT TOP (1) p.display_text FROM app.message m JOIN app.message_part p ON p.message_id = m.message_id
                 WHERE m.run_id = r.run_id AND m.role = 'user' AND p.part_type = 'text' ORDER BY p.part_no),
                (SELECT COUNT(*) FROM app.query_execution WHERE run_id = r.run_id AND purpose = 'chat'),
                -- A Tier 1 query is a report of the catalogue, which report_id names: there is no SQL to record (BR-AUD-E13-02).
                IIF(q.tier = 1, NULL, q.object_or_sql), q.params_json, q.guard_result_json, q.dry_run_result_json, q.rows, q.truncated,
                -- Every attempt that the guard rejected, also before the one that answered (AC-E13-02).
                (SELECT attempt_no AS attempt, JSON_VALUE(guard_result_json, '$.code') AS code, JSON_QUERY(guard_result_json, '$.violations') AS violations
                 FROM app.query_execution
                 WHERE run_id = r.run_id AND purpose = 'chat' AND JSON_VALUE(guard_result_json, '$.accepted') = 'false'
                 ORDER BY attempt_no, started_at
                 FOR JSON PATH)
            FROM app.run r
            OUTER APPLY (
                SELECT TOP (1) * FROM app.query_execution
                WHERE run_id = r.run_id AND purpose = 'chat'
                ORDER BY IIF(tier = @tier, 0, 1), IIF(error_code IS NULL, 0, 1), started_at DESC) q
            WHERE r.run_id = @run;
            """,
            connection);
        AddText(command, "@run", 64, run.RunId.Value);
        AddInt(command, "@tier", run.Tier);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
        {
            throw new RunStoreException("The run of the audit record does not exist.");
        }

        return new(
            Text(0), reader.GetInt32(1), Text(2), Text(3), Text(4), Text(5),
            reader.IsDBNull(6) ? null : reader.GetInt32(6), reader.IsDBNull(7) ? null : reader.GetBoolean(7), Text(8));

        string? Text(int column) => reader.IsDBNull(column) ? null : reader.GetString(column);
    }

    /// <summary>Who asked comes from the run and the tokens from the model calls. A second record of a run gives the id of the first.</summary>
    private async Task<string> InsertAsync(SqlConnection connection, AuditRunRecord run, RunFacts facts, CancellationToken ct)
    {
        await using var command = new SqlCommand(await IsChainedAsync(connection, ct) ? ChainRun : InsertRun, connection);
        var versions = run.Versions;
        var guard = GuardOf(facts.GuardJson);
        var rejections = facts.RejectionsJson is { } rejected ? Redactor.MaskJson(rejected) : null;
        AddAnsi(command, "@id", 30, AuditId.New(time.GetUtcNow()));
        AddText(command, "@run", 64, run.RunId.Value);
        AddAnsi(command, "@assertion", 12, run.UserAssertion ?? TenantUserContext.UserAssertion);
        AddTime(command, "@ended", run.EndedAt);
        AddText(command, "@question", MaxQuestion, Cut(Redactor.MaskText(run.Question ?? facts.Question ?? "")));
        AddText(command, "@transcription", 64, run.TranscriptionId);
        command.Parameters.Add("@tier", SqlDbType.TinyInt).Value = (object?)run.Tier ?? DBNull.Value;
        AddAnsi(command, "@catalogue", 64, versions.Catalogue);
        AddAnsi(command, "@prompt", 64, versions.Prompt);
        AddAnsi(command, "@tools", 64, versions.Tools);
        command.Parameters.Add("@build", SqlDbType.Char, 40).Value = versions.BuildSha;
        AddText(command, "@report", 100, run.Spec?.ReportId);
        AddText(command, "@spec", -1, run.Spec is { Kind: SpecKind.Metric } spec ? Redactor.MaskJson(QuerySpecJson.Write(spec)) : null);
        AddText(command, "@params", -1, facts.ParamsJson is { } parameters ? Redactor.MaskJson(parameters) : null);
        AddText(command, "@sql", -1, facts.Sql is { } sql ? Redactor.MaskText(sql) : null);
        AddAnsi(command, "@guard", 16, guard);
        AddText(command, "@reasons", -1, rejections);
        AddAnsi(command, "@dryRun", 16, DryRunOf(facts.DryRunJson));
        command.Parameters.Add("@attempts", SqlDbType.TinyInt).Value = Math.Min(facts.Attempts, byte.MaxValue);
        AddInt(command, "@rows", facts.Rows);
        command.Parameters.Add("@truncated", SqlDbType.Bit).Value = (object?)facts.Truncated ?? DBNull.Value;
        AddText(command, "@stages", 1_000, run.StagesMs is { } stages ? JsonSerializer.Serialize(stages) : null);
        AddAnsi(command, "@outcome", 12, run.Outcome);
        AddAnsi(command, "@error", 40, run.ErrorCode);
        AddAnsi(command, "@reason", 16, run.EndReason);
        AddAnsi(command, "@refusal", 40, run.RefusalCategory);
        AddAnsi(command, "@scope", 64, run.Scope?.Fingerprint);
        AddInt(command, "@dealers", run.Scope is { All: false } scope ? scope.DealerCodes.Count : null);
        AddAnsi(command, "@slot", 8, run.SecretSlot);
        AddAnsi(command, "@instance", 64, run.InstanceId ?? (instanceId.Length <= 64 ? instanceId : instanceId[^64..]));
        AddAnsi(command, "@trace", 32, run.TraceId);
        return (string)(await command.ExecuteScalarAsync(ct))!;
    }

    private static string? GuardOf(string? json)
    {
        if (json is null)
        {
            return null;
        }

        using var result = JsonDocument.Parse(json);
        return result.RootElement.TryGetProperty("accepted", out var accepted) && accepted.ValueKind == JsonValueKind.True ? "accepted" : "rejected";
    }

    private static string? DryRunOf(string? json)
    {
        if (json is null)
        {
            return null;
        }

        using var result = JsonDocument.Parse(json);
        return result.RootElement.TryGetProperty("errorNumber", out var error) && error.ValueKind == JsonValueKind.Number ? "failed" : "passed";
    }

    private static string Cut(string text) =>
        text.Length <= MaxQuestion ? text : text[..(char.IsHighSurrogate(text[MaxQuestion - 1]) ? MaxQuestion - 1 : MaxQuestion)];

    /// <param name="Question">Text of the user's message.</param>
    /// <param name="Attempts">Number of queries for the answer, with the rejected ones.</param>
    /// <param name="Sql">SQL of the model or of a metric; null for a report.</param>
    /// <param name="RejectionsJson">
    /// Attempt, code and rules of every statement that the guard rejected, as a JSON array; null without one. Not the
    /// message, which can quote a piece of the statement.
    /// </param>
    private sealed record RunFacts(
        string? Question, int Attempts, string? Sql, string? ParamsJson, string? GuardJson, string? DryRunJson, int? Rows, bool? Truncated, string? RejectionsJson);
}
