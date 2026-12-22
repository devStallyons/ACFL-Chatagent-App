using System.Data;
using Colorfly.Agent.Core.Audit;
using Colorfly.Agent.Core.Conversations;
using Colorfly.Agent.Core.Jobs;
using Colorfly.Agent.Core.Runs;
using Colorfly.Agent.Infrastructure.Conversations;
using Colorfly.Agent.Infrastructure.Users;
using Microsoft.Data.SqlClient;
using static Colorfly.Agent.Infrastructure.Runs.AgentDatabase;

namespace Colorfly.Agent.Infrastructure.Runs;

/// <summary>
/// Threads, runs and messages in the schema <c>app</c>. The unique indexes decide between requests that arrive at the
/// same time; a request that loses is tried again and then finds the row of the winner. Every transaction locks the
/// thread before the run and the run before the messages, so that two of them cannot block each other.
/// </summary>
/// <param name="connections">Connections to the agent database.</param>
/// <param name="time">Clock for what the caller does not date.</param>
public sealed class SqlRunStore(IAgentDbConnectionFactory connections, TimeProvider time) : IRunStore
{
    private const int TitleLength = 60;
    private const int DuplicateKeyInIndex = 2601;
    private const int DuplicateKey = 2627;

    private readonly AgentDatabase database = new(connections);

    public Task<RunStartResult> StartAsync(NewRun run, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(run);
        return database.UseAsync(run.Context.Caller, connection => TryStartAsync(connection, run, ct), ct);
    }

    public Task<bool> EndAsync(EndedRun run, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(run);
        return database.UseAsync(run.Context.Caller, connection => TryEndAsync(connection, run, ct), ct);
    }

    public Task<CancelRequestResult> RequestCancelAsync(TenantUserContext caller, RunId runId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(caller);
        return database.UseAsync(
            caller,
            async connection =>
            {
                // The same two statements for every caller; only the second one sees the run of someone else.
                await using var command = Command(connection, null, caller,
                    """
                    UPDATE app.run SET cancel_requested_at = COALESCE(cancel_requested_at, @now)
                    WHERE run_id = @run AND tenant_id = @tenant AND user_id = @user AND status = 'Running';

                    SELECT status, CASE WHEN tenant_id = @tenant AND user_id = @user THEN 1 ELSE 0 END FROM app.run WHERE run_id = @run;
                    """);
                AddText(command, "@run", 64, runId.Value);
                AddTime(command, "@now", time.GetUtcNow());
                (string Status, bool Own)? run;
                await using (var reader = await command.ExecuteReaderAsync(ct))
                {
                    run = await reader.ReadAsync(ct) ? (reader.GetString(0), reader.GetInt32(1) == 1) : null;
                }

                // Row-level security hides the runs of other tenants, so only the yes-or-no question sees them (FR-SEC-009).
                if (run is null)
                {
                    return await OwnedRows.IsForeignAsync(connection, null, caller, RefTypes.Run, runId.Value, ct)
                        ? CancelRequestResult.Foreign
                        : CancelRequestResult.NotFound;
                }

                if (!run.Value.Own)
                {
                    return CancelRequestResult.Foreign;
                }

                return Enum.Parse<RunStatus>(run.Value.Status) switch
                {
                    RunStatus.Running => CancelRequestResult.Requested,
                    RunStatus.Finished => CancelRequestResult.Finished,
                    RunStatus.Error => CancelRequestResult.Error,
                    _ => CancelRequestResult.Cancelled,
                };
            },
            ct);
    }

    public Task<IReadOnlyList<RunId>> GetCancelRequestsAsync(Guid tenantId, string instanceId, CancellationToken ct) => database.UseAsync<IReadOnlyList<RunId>>(
        tenantId,
        async connection =>
        {
            await using var command = new SqlCommand(
                "SELECT run_id FROM app.run WHERE instance_id = @instance AND status = 'Running' AND cancel_requested_at IS NOT NULL;", connection);
            AddAnsi(command, "@instance", 64, instanceId);
            await using var reader = await command.ExecuteReaderAsync(ct);
            var runs = new List<RunId>();
            while (await reader.ReadAsync(ct))
            {
                runs.Add(new RunId(reader.GetString(0)));
            }

            return runs;
        },
        ct);

    public Task BeatAsync(string instanceId, CancellationToken ct) => database.UseWithoutTenantAsync(
        async connection =>
        {
            // An instance that has been silent for a day is gone; the runs it left have been ended long before.
            await using var command = new SqlCommand(
                """
                UPDATE app.agent_instance SET last_seen = @now WHERE instance_id = @instance;
                IF @@ROWCOUNT = 0
                    INSERT INTO app.agent_instance (instance_id, last_seen) VALUES (@instance, @now);
                DELETE FROM app.agent_instance WHERE last_seen < DATEADD(DAY, -1, @now);
                """,
                connection);
            AddAnsi(command, "@instance", 64, instanceId);
            AddTime(command, "@now", time.GetUtcNow());
            return await command.ExecuteNonQueryAsync(ct);
        },
        ct);

    public Task<IReadOnlyList<OrphanedRun>> GetOrphanCandidatesAsync(SystemJob job, string instanceId, DateTimeOffset before, CancellationToken ct) =>
        database.UseForJobAsync<IReadOnlyList<OrphanedRun>>(
            job,
            async connection =>
            {
                await using var command = new SqlCommand(
                    """
                    SELECT r.run_id, r.tenant_id, r.instance_id, r.started_at
                    FROM app.run AS r
                    WHERE r.status = 'Running' AND r.started_at < @before
                      AND (r.instance_id = @instance
                           OR NOT EXISTS (SELECT 1 FROM app.agent_instance AS i WHERE i.instance_id = r.instance_id AND i.last_seen >= @before));
                    """,
                    connection);
                AddAnsi(command, "@instance", 64, instanceId);
                AddTime(command, "@before", before);
                await using var reader = await command.ExecuteReaderAsync(ct);
                var runs = new List<OrphanedRun>();
                while (await reader.ReadAsync(ct))
                {
                    runs.Add(new(new RunId(reader.GetString(0)), reader.GetGuid(1), reader.GetString(2), new(reader.GetDateTime(3), TimeSpan.Zero)));
                }

                return runs;
            },
            ct);

    public Task<bool> EndOrphanAsync(SystemJob job, RunId runId, DateTimeOffset endedAt, CancellationToken ct) => database.UseForJobAsync(
        job,
        async connection =>
        {
            await using var command = new SqlCommand(
                "UPDATE app.run SET status = 'Error', outcome = 'error', error_code = @error, ended_at = @now WHERE run_id = @run AND status = 'Running';", connection);
            AddText(command, "@run", 64, runId.Value);
            AddAnsi(command, "@error", 40, RunErrorCodes.NameOf(RunErrorCode.Internal));
            AddTime(command, "@now", endedAt);
            return await command.ExecuteNonQueryAsync(ct) > 0;
        },
        ct);

    /// <summary>
    /// The first 60 characters of the question with single spaces (BR-CONV-E04-19). The column holds 60 UTF-16 units, so
    /// a title with emoji can be shorter; no character is cut in half.
    /// </summary>
    internal static string TitleOf(string question)
    {
        var text = string.Join(' ', question.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (text.Length <= TitleLength)
        {
            return text;
        }

        var length = char.IsHighSurrogate(text[TitleLength - 1]) ? TitleLength - 1 : TitleLength;
        return text[..length].TrimEnd();
    }

    private static async Task<RunStartResult> TryStartAsync(SqlConnection connection, NewRun run, CancellationToken ct)
    {
        var context = run.Context;
        var caller = context.Caller;
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(ct);

        // 1: a thread of the caller; 2: one the caller has deleted, whose id stays taken until the purge; 0: somebody else's.
        int? ownThread;
        await using (var command = Command(connection, transaction, caller,
            """
            SELECT CASE WHEN tenant_id = @tenant AND user_id = @user THEN IIF(deleted_at IS NULL, 1, 2) ELSE 0 END
            FROM app.thread WITH (UPDLOCK) WHERE thread_id = @thread;
            """))
        {
            AddText(command, "@thread", 64, context.ThreadId);
            ownThread = (int?)await command.ExecuteScalarAsync(ct);
        }

        if (ownThread is 0 or 2)
        {
            return ownThread == 0 ? RunStartResult.ThreadNotFound : RunStartResult.ThreadDeleted;
        }

        await using (var command = Command(connection, transaction, caller,
            "SELECT CASE WHEN tenant_id = @tenant AND user_id = @user THEN 1 ELSE 0 END FROM app.run WHERE run_id = @run;"))
        {
            AddText(command, "@run", 64, context.RunId.Value);
            if ((int?)await command.ExecuteScalarAsync(ct) is { } ownRun)
            {
                return ownRun == 1 ? RunStartResult.RunIdUsed : RunStartResult.RunIdNotFound;
            }
        }

        if (ownThread is null)
        {
            await using var command = Command(connection, transaction, caller,
                """
                INSERT INTO app.thread (thread_id, tenant_id, user_id, title, created_at, last_activity_at)
                VALUES (@thread, @tenant, @user, @title, @now, @now);
                """);
            AddText(command, "@thread", 64, context.ThreadId);
            AddText(command, "@title", TitleLength, TitleOf(run.Turn.Text));
            AddTime(command, "@now", context.StartedAt);
            try
            {
                await command.ExecuteNonQueryAsync(ct);
            }
            catch (SqlException ex) when (ex.Number is DuplicateKey or DuplicateKeyInIndex)
            {
                if (await OwnedRows.IsForeignAsync(connection, transaction, caller, RefTypes.Thread, context.ThreadId, ct))
                {
                    return RunStartResult.ThreadNotFound; // the id of a thread of another tenant, which row-level security hides
                }

                throw; // another request was faster: tried again
            }
        }
        else
        {
            await using var command = Command(connection, transaction, caller,
                "SELECT COUNT(*) FROM app.run WHERE thread_id = @thread AND tenant_id = @tenant AND user_id = @user AND status = 'Running';");
            AddText(command, "@thread", 64, context.ThreadId);
            if ((int)(await command.ExecuteScalarAsync(ct))! > 0)
            {
                return RunStartResult.ThreadBusy;
            }

            await TouchThreadAsync(connection, transaction, context, context.StartedAt, ct);
        }

        await using (var command = Command(connection, transaction, caller,
            """
            INSERT INTO app.run (run_id, thread_id, tenant_id, user_id, role, client, input_mode, status, started_at, instance_id, is_eval)
            VALUES (@run, @thread, @tenant, @user, @role, @client, @mode, 'Running', @now, @instance, @eval);
            """))
        {
            AddText(command, "@run", 64, context.RunId.Value);
            AddText(command, "@thread", 64, context.ThreadId);
            AddAnsi(command, "@role", 16, caller.Role);
            AddAnsi(command, "@client", 48, caller.Client);
            AddAnsi(command, "@mode", 8, run.Turn.InputMode == InputMode.Voice ? "voice" : "text");
            AddTime(command, "@now", context.StartedAt);
            AddAnsi(command, "@instance", 64, run.InstanceId);
            AddBit(command, "@eval", context.IsEval);
            try
            {
                await command.ExecuteNonQueryAsync(ct);
            }
            catch (SqlException ex) when (ex.Number is DuplicateKey or DuplicateKeyInIndex)
            {
                if (await OwnedRows.IsForeignAsync(connection, transaction, caller, RefTypes.Run, context.RunId.Value, ct))
                {
                    return RunStartResult.RunIdNotFound; // the id of a run of another tenant, which row-level security hides
                }

                throw; // another request was faster: tried again
            }
        }

        await AddMessageAsync(
            connection, transaction, context, MessageId.NewUser(), run.ClientMessageId, "user", "complete", context.StartedAt,
            [new(run.Turn.Text)], tokens: default, ct);
        await transaction.CommitAsync(ct);
        return RunStartResult.Started;
    }

    private static async Task<bool> TryEndAsync(SqlConnection connection, EndedRun run, CancellationToken ct)
    {
        var context = run.Context;
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(ct);
        await TouchThreadAsync(connection, transaction, context, run.EndedAt, ct);

        await using (var command = Command(connection, transaction, context.Caller,
            """
            UPDATE app.run SET status = @status, tier = @tier, outcome = @outcome, error_code = @error, ended_at = @now
            WHERE run_id = @run AND tenant_id = @tenant AND user_id = @user AND status = 'Running';
            """))
        {
            AddText(command, "@run", 64, context.RunId.Value);
            AddAnsi(command, "@status", 12, run.Status.ToString());
            command.Parameters.Add("@tier", SqlDbType.TinyInt).Value = (object?)run.Outcome?.Tier ?? DBNull.Value;
            AddAnsi(command, "@outcome", 16, RunRecorder.OutcomeOf(run));
            AddAnsi(command, "@error", 40, run.Error is { } error ? RunErrorCodes.NameOf(error) : null);
            AddTime(command, "@now", run.EndedAt);
            if (await command.ExecuteNonQueryAsync(ct) == 0)
            {
                return false;
            }
        }

        var status = run.Status switch { RunStatus.Finished => "complete", RunStatus.Cancelled => "cancelled", _ => "error" };
        await AddMessageAsync(
            connection, transaction, context, run.AssistantMessageId, clientMessageId: null, "assistant", status, run.EndedAt,
            run.Parts, (run.InputTokens, run.OutputTokens), ct);

        // A run without a scope does not prove the role that the app sent (DR-0238), and in an evaluation the user did not ask.
        if (context is { Scope: not null, IsEval: false })
        {
            await using var command = Command(connection, transaction, context.Caller, TenantUserStore.SeenSql);
            AddAnsi(command, "@role", 16, context.Caller.Role);
            AddTime(command, "@started", context.StartedAt);
            await command.ExecuteNonQueryAsync(ct);
        }

        await transaction.CommitAsync(ct);
        return true;
    }

    private static async Task TouchThreadAsync(
        SqlConnection connection, SqlTransaction transaction, RunContext context, DateTimeOffset now, CancellationToken ct)
    {
        await using var command = Command(connection, transaction, context.Caller,
            "UPDATE app.thread SET last_activity_at = @now WHERE thread_id = @thread AND tenant_id = @tenant AND user_id = @user;");
        AddText(command, "@thread", 64, context.ThreadId);
        AddTime(command, "@now", now);
        await command.ExecuteNonQueryAsync(ct);
    }

    // The caller holds the lock on the thread, so the next number is free.
    private static async Task AddMessageAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        RunContext context,
        string messageId,
        string? clientMessageId,
        string role,
        string status,
        DateTimeOffset now,
        IReadOnlyList<MessagePart> parts,
        (int? Input, int? Output) tokens,
        CancellationToken ct)
    {
        await using (var command = Command(connection, transaction, context.Caller,
            """
            INSERT INTO app.message (message_id, client_message_id, thread_id, run_id, tenant_id, user_id, role, seq, status, input_tokens, output_tokens, created_at)
            SELECT @message, @client, @thread, @run, @tenant, @user, @role, COALESCE(MAX(seq), 0) + 1, @status, @input, @output, @now
            FROM app.message WHERE thread_id = @thread AND tenant_id = @tenant AND user_id = @user;
            """))
        {
            AddAnsi(command, "@message", 30, messageId);
            AddText(command, "@client", 64, clientMessageId);
            AddText(command, "@thread", 64, context.ThreadId);
            AddText(command, "@run", 64, context.RunId.Value);
            AddAnsi(command, "@role", 10, role);
            AddAnsi(command, "@status", 10, status);
            AddInt(command, "@input", tokens.Input);
            AddInt(command, "@output", tokens.Output);
            AddTime(command, "@now", now);
            await command.ExecuteNonQueryAsync(ct);
        }

        for (var i = 0; i < parts.Count; i++)
        {
            // The history of the model reads llm_text, with the PII tokens of the model; replay reads display_text (BR-CONV-E04-18).
            await using var command = Command(connection, transaction, context.Caller,
                """
                INSERT INTO app.message_part (message_id, tenant_id, part_no, part_type, name, llm_text, display_text, content_json)
                VALUES (@message, @tenant, @no, @type, @name, @llm, @text, @json);
                """);
            AddAnsi(command, "@message", 30, messageId);
            command.Parameters.Add("@no", SqlDbType.SmallInt).Value = i + 1;
            AddAnsi(command, "@type", 12, TypeOf(parts[i].Type));
            AddText(command, "@name", 64, parts[i].Name);
            AddText(command, "@text", -1, parts[i].Text);
            AddText(command, "@llm", -1, parts[i].LlmText ?? parts[i].Text);
            AddText(command, "@json", -1, parts[i].Json);
            await command.ExecuteNonQueryAsync(ct);
        }
    }

    private static string TypeOf(MessagePartType type) => type switch
    {
        MessagePartType.Text => "text",
        MessagePartType.ToolCall => "tool_call",
        MessagePartType.ToolResult => "tool_result",
        MessagePartType.Custom => "custom",
        _ => throw new ArgumentOutOfRangeException(nameof(type), type, null),
    };
}
