using System.Data;
using Colorfly.Agent.Core.Cost;
using Colorfly.Agent.Core.Llm;
using Colorfly.Agent.Core.Runs;
using Colorfly.Agent.Infrastructure.Cost;
using Colorfly.Agent.Infrastructure.Runs;
using Microsoft.Data.SqlClient;

namespace Colorfly.Agent.Infrastructure.Llm;

/// <summary>Writes to <c>app.llm_call</c> as the runtime login, with the cost of the call.</summary>
/// <param name="database">The agent database.</param>
/// <param name="usage">Told after a summary, which no run end follows.</param>
/// <param name="metrics">Counts the call.</param>
internal sealed class SqlLlmCallStore(AgentDatabase database, IUsageRecorder usage, CostMetrics metrics) : ILlmCallStore
{
    public async Task AddAsync(LlmCallRecord record, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(record);
        var (call, tokens) = (record.Call, record.Call.Usage);
        var id = Guid.CreateVersion7(record.StartedAt);
        var cost = await database.UseAsync(
            call.Run.Caller,
            async connection =>
            {
                // The run id alone decides about the thread, so a call can never be filed under another one.
                await using var command = AgentDatabase.Command(connection, null, call.Run.Caller,
                    $"""
                    SET XACT_ABORT ON;
                    BEGIN TRANSACTION;
                    INSERT INTO app.llm_call
                        (llm_call_id, run_id, tenant_id, seq, purpose, route, model_wire_id, model_canonical_id, effort, prefix_hash,
                         input_tokens, cache_read_tokens, cache_write_tokens, output_tokens, stop_reason, attempts, error_type,
                         latency_ms, first_event_ms, started_at)
                    SELECT @id, run_id, tenant_id, @seq, @purpose, @route, @wire, @canonical, @effort, @prefix,
                         @input, @cacheRead, @cacheWrite, @output, @stop, @attempts, @error, @latency, @firstEvent, @started
                    FROM app.run WHERE run_id = @run AND tenant_id = @tenant AND user_id = @user;

                    {UsageStore.SetCost}
                    OUTPUT inserted.cost_usd
                    {UsageStore.FromCallsWithPrice}
                    WHERE c.llm_call_id = @id;
                    COMMIT;
                    """);
                command.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = id;
                AgentDatabase.AddText(command, "@run", 64, call.Run.RunId.Value);
                AgentDatabase.AddInt(command, "@seq", call.Seq);
                AgentDatabase.AddAnsi(command, "@purpose", 20, call.Purpose switch
                {
                    LlmPurpose.Loop => "loop",
                    LlmPurpose.Regenerate => "regenerate",
                    _ => "summary",
                });
                AgentDatabase.AddAnsi(command, "@route", 12, record.Route switch
                {
                    LlmRoute.ClaudeApi => "claude_api",
                    _ => throw new InvalidOperationException("The route has no name in the database."),
                });
                AgentDatabase.AddAnsi(command, "@wire", 64, record.WireModel);
                AgentDatabase.AddAnsi(command, "@canonical", 32, ModelId.Canonical(record.WireModel));
                AgentDatabase.AddAnsi(command, "@effort", 8, call.Effort);
                AgentDatabase.AddAnsi(command, "@prefix", 64, call.PrefixHash);
                AgentDatabase.AddInt(command, "@input", tokens?.Input);
                AgentDatabase.AddInt(command, "@cacheRead", tokens?.CacheRead);
                AgentDatabase.AddInt(command, "@cacheWrite", tokens?.CacheWrite);
                AgentDatabase.AddInt(command, "@output", tokens?.Output);
                AgentDatabase.AddAnsi(command, "@stop", 20, call.StopReason);
                AgentDatabase.AddInt(command, "@attempts", record.Attempts);
                AgentDatabase.AddAnsi(command, "@error", 40, record.ErrorType);
                AgentDatabase.AddInt(command, "@latency", (int)record.Latency.TotalMilliseconds);
                AgentDatabase.AddInt(command, "@firstEvent", (int?)call.FirstEvent?.TotalMilliseconds);
                AgentDatabase.AddTime(command, "@started", record.StartedAt);
                return await command.ExecuteScalarAsync(ct); // null without the run, DBNull without a price
            },
            ct);
        if (cost is null)
        {
            throw new RunStoreException("The run of the model call does not exist.");
        }

        metrics.CallRecorded(record, cost as decimal?);
        if (call.Purpose == LlmPurpose.Summary)
        {
            await usage.RecordAsync(call.Run.Caller.TenantId, record.StartedAt, ct);
        }
    }
}
