using System.Data;
using Colorfly.Agent.Core.Conversations;
using Colorfly.Agent.Core.Runs;
using Colorfly.Agent.Infrastructure.Runs;
using Microsoft.Data.SqlClient;
using static Colorfly.Agent.Infrastructure.Runs.AgentDatabase;

namespace Colorfly.Agent.Infrastructure.Conversations;

/// <summary>
/// The threads of a user in the schema <c>app</c> (E03 §3.4). <see cref="SqlRunStore"/> writes them. The indexes
/// <c>IX_thread_owner</c> and <c>UQ_message_seq</c> serve the pages.
/// </summary>
internal sealed class SqlThreadStore(AgentDatabase database, IForeignReferenceLog foreignReferences, TimeProvider time) : IThreadStore
{
    // The id decides between equal times, so that a page never gives a thread twice or leaves one out.
    private const string FirstThreads =
        """
        SELECT TOP (@count) thread_id, title, created_at, last_activity_at
        FROM app.thread
        WHERE tenant_id = @tenant AND user_id = @user AND deleted_at IS NULL
        ORDER BY last_activity_at DESC, thread_id DESC;
        """;

    private const string NextThreads =
        """
        SELECT TOP (@count) thread_id, title, created_at, last_activity_at
        FROM app.thread
        WHERE tenant_id = @tenant AND user_id = @user AND deleted_at IS NULL
          AND last_activity_at <= @at AND (last_activity_at < @at OR thread_id < @after)
        ORDER BY last_activity_at DESC, thread_id DESC;
        """;

    public Task<IReadOnlyList<ThreadInfo>> ListAsync(TenantUserContext caller, ThreadPosition? after, int count, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentOutOfRangeException.ThrowIfLessThan(count, 1);
        return database.UseAsync<IReadOnlyList<ThreadInfo>>(
            caller,
            async connection =>
            {
                await using var command = Command(connection, null, caller, after is null ? FirstThreads : NextThreads);
                command.Parameters.Add("@count", SqlDbType.Int).Value = count;
                if (after is not null)
                {
                    AddTime(command, "@at", after.LastActivityAt);
                    AddText(command, "@after", 64, after.ThreadId);
                }

                await using var reader = await command.ExecuteReaderAsync(ct);
                var threads = new List<ThreadInfo>();
                while (await reader.ReadAsync(ct))
                {
                    threads.Add(new(reader.GetString(0), reader.GetString(1), Utc(reader, 2), Utc(reader, 3)));
                }

                return threads;
            },
            ct);
    }

    public Task<IReadOnlyList<StoredMessage>> ReadMessagesAsync(
        TenantUserContext caller, string threadId, int? beforeSeq, int count, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(threadId);
        ArgumentOutOfRangeException.ThrowIfLessThan(count, 1);
        return database.UseAsync<IReadOnlyList<StoredMessage>>(
            caller,
            async connection =>
            {
                // One batch: whether the thread is there, the page of messages, and the parts the app may see. A file
                // that cannot be downloaded any more (E09: Ready and not expired) is marked; a missing row is as good as gone.
                await using var command = Command(connection, null, caller,
                    """
                    SELECT COUNT(*) FROM app.thread WHERE thread_id = @thread AND tenant_id = @tenant AND user_id = @user AND deleted_at IS NULL;

                    SELECT TOP (@count) message_id, run_id, role, seq, status, created_at
                    FROM app.message
                    WHERE thread_id = @thread AND tenant_id = @tenant AND user_id = @user AND seq < @before
                    ORDER BY seq DESC;

                    SELECT p.message_id, p.name, p.display_text, p.content_json,
                           CASE WHEN p.name = N'colorfly.file' AND NOT EXISTS (
                                    SELECT 1 FROM app.[file] AS f
                                    WHERE f.file_id = CAST(JSON_VALUE(p.content_json, '$.fileId') AS varchar(30)) COLLATE Latin1_General_100_BIN2
                                      AND f.tenant_id = @tenant AND f.user_id = @user AND f.status = 'Ready' AND f.expires_at > @now)
                                THEN 1 ELSE 0 END
                    FROM app.message_part AS p
                    WHERE p.tenant_id = @tenant AND p.part_type IN ('text', 'custom')
                      AND p.message_id IN (SELECT TOP (@count) m.message_id FROM app.message AS m
                                           WHERE m.thread_id = @thread AND m.tenant_id = @tenant AND m.user_id = @user AND m.seq < @before
                                           ORDER BY m.seq DESC)
                    ORDER BY p.message_id, p.part_no;
                    """);
                AddText(command, "@thread", 64, threadId);
                command.Parameters.Add("@count", SqlDbType.Int).Value = count;
                command.Parameters.Add("@before", SqlDbType.Int).Value = beforeSeq ?? int.MaxValue;
                AddTime(command, "@now", time.GetUtcNow());

                var headers = new List<(string Id, string RunId, string Role, int Seq, string Status, DateTimeOffset CreatedAt)>();
                var parts = new Dictionary<string, List<StoredPart>>(StringComparer.Ordinal);
                await using (var reader = await command.ExecuteReaderAsync(ct))
                {
                    await reader.ReadAsync(ct);
                    if (reader.GetInt32(0) == 0)
                    {
                        await reader.CloseAsync();
                        throw await OwnedRows.NotFoundAsync(connection, caller, foreignReferences, RefTypes.Thread, threadId, ct);
                    }

                    await reader.NextResultAsync(ct);
                    while (await reader.ReadAsync(ct))
                    {
                        headers.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetInt32(3), reader.GetString(4), Utc(reader, 5)));
                    }

                    await reader.NextResultAsync(ct);
                    while (await reader.ReadAsync(ct))
                    {
                        var messageId = reader.GetString(0);
                        if (!parts.TryGetValue(messageId, out var list))
                        {
                            parts[messageId] = list = [];
                        }

                        list.Add(reader.IsDBNull(1)
                            ? new StoredPart(reader.IsDBNull(2) ? string.Empty : reader.GetString(2), null, null)
                            : new StoredPart(null, reader.GetString(1), reader.IsDBNull(3) ? null : reader.GetString(3)) { FileGone = reader.GetInt32(4) == 1 });
                    }
                }

                return [.. headers.Select(m => new StoredMessage(m.Id, m.RunId, m.Role, m.Seq, m.Status, m.CreatedAt, parts.GetValueOrDefault(m.Id) ?? []))];
            },
            ct);
    }

    public Task<IReadOnlyList<RunId>> DeleteAsync(TenantUserContext caller, string threadId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(threadId);
        return database.UseAsync<IReadOnlyList<RunId>>(
            caller,
            async connection =>
            {
                var now = time.GetUtcNow();
                var runs = new List<RunId>();
                await using (var transaction = (SqlTransaction)await connection.BeginTransactionAsync(ct))
                {
                    // The thread before the run, as in SqlRunStore: a run that starts now either sees the deletion or is stopped here.
                    await using (var command = Command(connection, transaction, caller,
                        "UPDATE app.thread SET deleted_at = @now WHERE thread_id = @thread AND tenant_id = @tenant AND user_id = @user AND deleted_at IS NULL;"))
                    {
                        AddText(command, "@thread", 64, threadId);
                        AddTime(command, "@now", now);
                        if (await command.ExecuteNonQueryAsync(ct) == 0)
                        {
                            await transaction.RollbackAsync(ct);
                            throw await OwnedRows.NotFoundAsync(connection, caller, foreignReferences, RefTypes.Thread, threadId, ct);
                        }
                    }

                    // The PII token map goes with the thread at once (E15 §3.4 step 10): its values are no longer needed for anything.
                    await using (var command = Command(connection, transaction, caller,
                        "DELETE FROM app.pii_token_map WHERE thread_id = @thread AND tenant_id = @tenant;"))
                    {
                        AddText(command, "@thread", 64, threadId);
                        await command.ExecuteNonQueryAsync(ct);
                    }

                    // Its files can no longer be downloaded; the hourly file purge deletes their bytes (E09 §3.5, FR-EXP-008).
                    await using (var command = Command(connection, transaction, caller,
                        """
                        UPDATE f SET status = 'Expired', expires_at = IIF(f.expires_at < @now, f.expires_at, @now)
                        FROM app.[file] AS f JOIN app.run AS r ON r.run_id = f.run_id
                        WHERE r.thread_id = @thread AND r.tenant_id = @tenant AND f.tenant_id = @tenant AND f.status <> 'Deleted';
                        """))
                    {
                        AddText(command, "@thread", 64, threadId);
                        AddTime(command, "@now", now);
                        await command.ExecuteNonQueryAsync(ct);
                    }

                    // The same note as a cancel by the user (UC-API-03): the instance that works on the run finds it.
                    await using (var command = Command(connection, transaction, caller,
                        """
                        UPDATE app.run SET cancel_requested_at = COALESCE(cancel_requested_at, @now)
                        OUTPUT inserted.run_id
                        WHERE thread_id = @thread AND tenant_id = @tenant AND user_id = @user AND status = 'Running';
                        """))
                    {
                        AddText(command, "@thread", 64, threadId);
                        AddTime(command, "@now", now);
                        await using var reader = await command.ExecuteReaderAsync(ct);
                        while (await reader.ReadAsync(ct))
                        {
                            runs.Add(new RunId(reader.GetString(0)));
                        }
                    }

                    await transaction.CommitAsync(ct);
                }

                return runs;
            },
            ct);
    }

    private static DateTimeOffset Utc(SqlDataReader reader, int ordinal) => new(DateTime.SpecifyKind(reader.GetDateTime(ordinal), DateTimeKind.Utc));
}
