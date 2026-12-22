using Colorfly.Agent.Core.Runs;
using Colorfly.Agent.Infrastructure.Runs;
using Microsoft.Data.SqlClient;
using static Colorfly.Agent.Infrastructure.Runs.AgentDatabase;

namespace Colorfly.Agent.Infrastructure.Audit;

/// <summary>Adds up <c>app.llm_call</c> and <c>app.query_execution</c> of a run.</summary>
internal sealed class SqlRunStatsReader(AgentDatabase database) : IRunStatsReader
{
    public Task<RunStats> ReadAsync(Guid tenantId, RunId runId, CancellationToken ct) => database.UseAsync(
        tenantId,
        async connection =>
        {
            // The model calls without the summary, as in the audit record (SqlAuditLog).
            await using var command = new SqlCommand(
                """
                SELECT c.calls, c.tokens_in, c.tokens_cache_read, c.tokens_cache_write, c.tokens_out, c.cost_usd, q.query_ms
                FROM (
                    SELECT COUNT(*) AS calls, ISNULL(SUM(CAST(input_tokens AS bigint)), 0) AS tokens_in,
                        ISNULL(SUM(CAST(cache_read_tokens AS bigint)), 0) AS tokens_cache_read,
                        ISNULL(SUM(CAST(cache_write_tokens AS bigint)), 0) AS tokens_cache_write,
                        ISNULL(SUM(CAST(output_tokens AS bigint)), 0) AS tokens_out, ISNULL(SUM(cost_usd), 0) AS cost_usd
                    FROM app.llm_call WHERE run_id = @run AND purpose <> 'summary') c
                CROSS JOIN (SELECT ISNULL(SUM(CAST(duration_ms AS bigint)), 0) AS query_ms FROM app.query_execution WHERE run_id = @run) q;
                """,
                connection);
            AddText(command, "@run", 64, runId.Value);
            await using var reader = await command.ExecuteReaderAsync(ct);
            await reader.ReadAsync(ct);
            return new RunStats(
                reader.GetInt32(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3), reader.GetInt64(4), reader.GetDecimal(5), reader.GetInt64(6));
        },
        ct);
}
