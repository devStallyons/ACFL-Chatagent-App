using System.Data;
using System.Text.Json;
using System.Text.Json.Serialization;
using Colorfly.Agent.Core.Conversations;
using Colorfly.Agent.Core.Runs;
using Colorfly.Agent.Infrastructure.Runs;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using static Colorfly.Agent.Infrastructure.Runs.AgentDatabase;

namespace Colorfly.Agent.Infrastructure.Conversations;

/// <summary>Summaries, last queries and the history of a thread. <see cref="SqlRunStore"/> writes the messages.</summary>
internal sealed class SqlConversationStore(
    AgentDatabase database,
    ITokenEstimator tokens,
    IForeignReferenceLog foreignReferences,
    MemoryMetrics metrics,
    IOptions<MemoryOptions> options,
    TimeProvider time) : IConversationStore, ILastQuerySpecStore
{
    private static readonly JsonSerializerOptions PatchJson =
        new(QuerySpecJson.Options) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    private readonly MemoryOptions options = options.Value;

    public Task<ConversationContext> BuildContextAsync(
        TenantUserContext caller, string threadId, string newMessage, int otherTokens, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(threadId);
        ArgumentOutOfRangeException.ThrowIfNegative(otherTokens);
        return database.UseAsync(
            caller,
            async connection =>
            {
                var memory = await ReadAsync(connection, caller, threadId, options.HistoryTurns, newestFirst: true, ct);
                var estimate = otherTokens + tokens.Estimate(newMessage) + memory.FixedTokens;
                var first = memory.Turns.Count;
                while (first > 0 && estimate + TokensOf(memory.Turns[first - 1]) <= options.InputBudgetTokens)
                {
                    estimate += TokensOf(memory.Turns[--first]);
                }

                if (first > 0 && !memory.SummaryDue)
                {
                    await SetSummaryDueAsync(connection, null, caller, threadId, due: true, ct);
                }

                metrics.ContextBuilt(caller.TenantId, estimate);
                return new ConversationContext(
                    memory.SummaryText, memory.LastQuery, [.. memory.Turns.Skip(first)], estimate, options.InputBudgetTokens, DroppedTurns: first);
            },
            ct);
    }

    public Task<LastQuerySpec?> GetLatestAsync(TenantUserContext caller, string threadId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(threadId);
        return database.UseAsync(
            caller,
            async connection => (await ReadAsync(connection, caller, threadId, maxTurns: 0, newestFirst: true, ct)).LastQuery, ct);
    }

    public Task<LastQuerySpec> SaveAsync(RunContext run, QuerySpec spec, PatchedSpec? patched, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(spec);
        return database.UseAsync(
            run.Caller,
            async connection =>
            {
                // When two requests take the same number, the second one fails on the key and is tried again.
                await using var command = Command(connection, null, run.Caller,
                    """
                    INSERT INTO app.last_query_spec (thread_id, version, tenant_id, user_id, run_id, tier, spec_json, patch_json, diff_json, created_at)
                    OUTPUT inserted.version
                    SELECT r.thread_id,
                           COALESCE((SELECT MAX(s.version) FROM app.last_query_spec AS s
                                     WHERE s.thread_id = r.thread_id AND s.tenant_id = @tenant AND s.user_id = @user), 0) + 1,
                           r.tenant_id, r.user_id, r.run_id, @tier, @spec, @patch, @diff, @now
                    FROM app.run AS r
                    JOIN app.thread AS t ON t.thread_id = r.thread_id AND t.tenant_id = @tenant AND t.user_id = @user AND t.deleted_at IS NULL
                    WHERE r.run_id = @run AND r.thread_id = @thread AND r.tenant_id = @tenant AND r.user_id = @user;
                    """);
                AddText(command, "@run", 64, run.RunId.Value);
                AddText(command, "@thread", 64, run.ThreadId);
                command.Parameters.Add("@tier", SqlDbType.TinyInt).Value = spec.Tier;
                AddText(command, "@spec", -1, QuerySpecJson.Write(spec));
                AddText(command, "@patch", -1, patched is null ? null : JsonSerializer.Serialize(patched.Patch, PatchJson));
                AddText(command, "@diff", -1, patched is null ? null : JsonSerializer.Serialize(patched.Changes, QuerySpecJson.Options));
                AddTime(command, "@now", time.GetUtcNow());
                return await command.ExecuteScalarAsync(ct) is int version
                    ? new LastQuerySpec(run.ThreadId, version, run.RunId, spec)
                    : throw await OwnedRows.NotFoundAsync(connection, run.Caller, foreignReferences, RefTypes.Run, run.RunId.Value, ct);
            },
            ct);
    }

    /// <summary>The memory with the oldest turns that are not in the summary yet.</summary>
    public Task<ThreadMemory> ReadForSummaryAsync(TenantUserContext caller, string threadId, int maxTurns, CancellationToken ct) =>
        database.UseAsync(caller, connection => ReadAsync(connection, caller, threadId, maxTurns, newestFirst: false, ct), ct);

    /// <summary>
    /// Stores the next version. False when there is one already, written by another instance, or the thread is gone.
    /// </summary>
    /// <param name="run">The run that made the summary due.</param>
    /// <param name="version">The new version.</param>
    /// <param name="summary">The summary.</param>
    /// <param name="coversUntilSeq">Last message it covers.</param>
    /// <param name="stillDue">Whether turns are left that should be summarised as well.</param>
    /// <param name="ct">Cancels the call.</param>
    public Task<bool> AddSummaryAsync(RunContext run, int version, SummaryDraft summary, int coversUntilSeq, bool stillDue, CancellationToken ct) =>
        database.UseAsync(
            run.Caller,
            async connection =>
            {
                await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(ct);
                await SetSummaryDueAsync(connection, transaction, run.Caller, run.ThreadId, stillDue, ct);
                await using var command = Command(connection, transaction, run.Caller,
                    """
                    INSERT INTO app.conversation_summary
                        (thread_id, version, tenant_id, user_id, summary_text, covers_until_seq, prompt_version, input_tokens, output_tokens, created_at)
                    SELECT t.thread_id, @version, t.tenant_id, t.user_id, @text, @covers, @prompt, @input, @output, @now
                    FROM app.thread AS t
                    WHERE t.thread_id = @thread AND t.tenant_id = @tenant AND t.user_id = @user AND t.deleted_at IS NULL
                      AND NOT EXISTS (SELECT 1 FROM app.conversation_summary AS s
                                      WHERE s.thread_id = @thread AND s.tenant_id = @tenant AND s.user_id = @user AND s.version >= @version);
                    """);
                AddText(command, "@thread", 64, run.ThreadId);
                AddInt(command, "@version", version);
                AddText(command, "@text", -1, summary.Text);
                AddInt(command, "@covers", coversUntilSeq);
                AddAnsi(command, "@prompt", 32, summary.PromptVersion);
                AddInt(command, "@input", summary.InputTokens);
                AddInt(command, "@output", summary.OutputTokens);
                AddTime(command, "@now", time.GetUtcNow());
                if (await command.ExecuteNonQueryAsync(ct) == 0)
                {
                    return false;
                }

                await transaction.CommitAsync(ct);
                return true;
            },
            ct);

    public Task MarkSummaryDueAsync(TenantUserContext caller, string threadId, CancellationToken ct) => database.UseAsync(
        caller,
        connection => SetSummaryDueAsync(connection, null, caller, threadId, due: true, ct), ct);

    public int TokensOf(ConversationTurn turn) =>
        tokens.Estimate(turn.UserText) + tokens.Estimate(turn.AssistantText) + tokens.Estimate(turn.InterpretationText);

    private static async Task<int> SetSummaryDueAsync(
        SqlConnection connection, SqlTransaction? transaction, TenantUserContext caller, string threadId, bool due, CancellationToken ct)
    {
        await using var command = Command(connection, transaction, caller,
            "UPDATE app.thread SET summary_due = @due WHERE thread_id = @thread AND tenant_id = @tenant AND user_id = @user;");
        AddText(command, "@thread", 64, threadId);
        AddBit(command, "@due", due);
        return await command.ExecuteNonQueryAsync(ct);
    }

    /// <exception cref="NotFoundException">The thread is not one of the caller.</exception>
    private async Task<ThreadMemory> ReadAsync(
        SqlConnection connection, TenantUserContext caller, string threadId, int maxTurns, bool newestFirst, CancellationToken ct)
    {
        // A turn is a finished run: question and answer are both complete. Of the answer only the texts and the
        // interpretation are read, never a tool call (BR-CONV-E04-04, -05).
        await using var command = Command(connection, null, caller,
            """
            SELECT summary_due FROM app.thread
            WHERE thread_id = @thread AND tenant_id = @tenant AND user_id = @user AND deleted_at IS NULL;

            DECLARE @version int = 0, @covers int = 0, @summary nvarchar(max);
            SELECT TOP (1) @version = version, @covers = covers_until_seq, @summary = summary_text
            FROM app.conversation_summary
            WHERE thread_id = @thread AND tenant_id = @tenant AND user_id = @user
            ORDER BY version DESC;
            SELECT @version, @summary;

            -- Only of a run that has answered: a stopped or failed one may have stored its query before it ended.
            SELECT TOP (1) s.version, s.run_id, s.spec_json
            FROM app.last_query_spec AS s
            JOIN app.run AS r ON r.run_id = s.run_id AND r.tenant_id = @tenant AND r.user_id = @user AND r.status = 'Finished'
            WHERE s.thread_id = @thread AND s.tenant_id = @tenant AND s.user_id = @user
            ORDER BY s.version DESC;

            WITH turns AS
            (
                SELECT TOP (@turns) a.seq, a.message_id AS answer_id, q.message_id AS question_id
                FROM app.message AS a
                JOIN app.message AS q ON q.run_id = a.run_id AND q.thread_id = @thread AND q.tenant_id = @tenant AND q.user_id = @user
                                     AND q.role = 'user' AND q.status = 'complete'
                WHERE a.thread_id = @thread AND a.tenant_id = @tenant AND a.user_id = @user
                  AND a.role = 'assistant' AND a.status = 'complete' AND a.seq > @covers
                ORDER BY CASE WHEN @newest = 1 THEN -a.seq ELSE a.seq END
            )
            SELECT t.seq,
                   CASE WHEN p.message_id = t.question_id THEN 1 WHEN p.part_type = 'text' THEN 2 ELSE 3 END,
                   CASE WHEN p.part_type = 'text' THEN p.llm_text ELSE JSON_VALUE(p.content_json, '$.text') END
            FROM turns AS t
            JOIN app.message_part AS p ON p.message_id IN (t.question_id, t.answer_id) AND p.tenant_id = @tenant
            WHERE p.part_type = 'text' OR (p.part_type = 'custom' AND p.name = 'colorfly.interpretation')
            ORDER BY t.seq, 2, p.part_no;
            """);
        AddText(command, "@thread", 64, threadId);
        AddInt(command, "@turns", maxTurns);
        AddBit(command, "@newest", newestFirst);

        bool? summaryDue = null;
        var version = 0;
        string? summary = null;
        LastQuerySpec? lastQuery = null;
        var fixedTokens = 0;
        var parts = new List<(int Seq, int Kind, string Text)>();
        await using (var reader = await command.ExecuteReaderAsync(ct))
        {
            if (await reader.ReadAsync(ct))
            {
                summaryDue = reader.GetBoolean(0);
            }

            await reader.NextResultAsync(ct);
            if (await reader.ReadAsync(ct))
            {
                version = reader.GetInt32(0);
                summary = reader.IsDBNull(1) ? null : reader.GetString(1);
                fixedTokens += tokens.Estimate(summary);
            }

            await reader.NextResultAsync(ct);
            if (await reader.ReadAsync(ct))
            {
                var json = reader.GetString(2);
                lastQuery = new(threadId, reader.GetInt32(0), new RunId(reader.GetString(1)), JsonSerializer.Deserialize<QuerySpec>(json, QuerySpecJson.Options)!);
                fixedTokens += tokens.Estimate(json);
            }

            await reader.NextResultAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                if (!reader.IsDBNull(2))
                {
                    parts.Add((reader.GetInt32(0), reader.GetInt32(1), reader.GetString(2)));
                }
            }
        }

        if (summaryDue is not { } due)
        {
            throw await OwnedRows.NotFoundAsync(connection, caller, foreignReferences, RefTypes.Thread, threadId, ct);
        }

        var turns = parts.GroupBy(p => p.Seq)
            .Select(g => new ConversationTurn(g.Key, TextOf(g, 1) ?? "", TextOf(g, 2) ?? "", TextOf(g, 3)))
            .Where(t => t.UserText.Length > 0 && (t.AssistantText.Length > 0 || t.InterpretationText is not null))
            .ToList();
        return new(due, version, summary, lastQuery, turns, fixedTokens);

        static string? TextOf(IEnumerable<(int Seq, int Kind, string Text)> turn, int kind)
        {
            var text = string.Join("\n\n", turn.Where(p => p.Kind == kind).Select(p => p.Text));
            return text.Length > 0 ? text : null;
        }
    }
}

/// <param name="SummaryDue">The thread is marked for a summary.</param>
/// <param name="SummaryVersion">0 when there is none.</param>
/// <param name="SummaryText">The newest summary, or null.</param>
/// <param name="LastQuery">The newest last query, or null.</param>
/// <param name="Turns">Turns behind the summary, oldest first.</param>
/// <param name="FixedTokens">Estimated tokens of summary and last query.</param>
internal sealed record ThreadMemory(
    bool SummaryDue, int SummaryVersion, string? SummaryText, LastQuerySpec? LastQuery, IReadOnlyList<ConversationTurn> Turns, int FixedTokens);
