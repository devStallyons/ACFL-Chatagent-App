using Colorfly.Agent.Core.Jobs;
using Colorfly.Agent.Infrastructure.Runs;
using Microsoft.Data.SqlClient;
using static Colorfly.Agent.Infrastructure.Runs.AgentDatabase;

namespace Colorfly.Agent.Infrastructure.Conversations.Jobs;

/// <summary>
/// The deletes of the retention purge (E04 UC-CONV-06, DR-0076). It works across all tenants: with row-level security
/// (FR-SEC-009) it needs the system connection of the named job (E15 §3.7 step 4).
/// </summary>
internal sealed class ConversationPurgeStore(AgentDatabase database)
{
    private const int TimeoutSeconds = 300;

    /// <summary>Deletes at most <paramref name="batch"/> result sets past their expiry, with their chunks, in one transaction.</summary>
    /// <returns>Result sets deleted.</returns>
    public Task<int> PurgeResultsAsync(DateTimeOffset now, int batch, CancellationToken ct) => database.UseForJobAsync(
        SystemJob.ConversationPurge,
        async connection =>
        {
            await using var command = CommandOf(connection,
                """
                SET XACT_ABORT ON;
                BEGIN TRANSACTION;
                DECLARE @handles TABLE (handle varchar(30) COLLATE Latin1_General_100_BIN2 NOT NULL PRIMARY KEY);
                INSERT INTO @handles (handle) SELECT TOP (@batch) handle FROM app.result_set WITH (UPDLOCK, READPAST) WHERE expires_at <= @now;
                DELETE c FROM app.result_chunk AS c JOIN @handles AS h ON h.handle = c.handle;
                DELETE r FROM app.result_set AS r JOIN @handles AS h ON h.handle = r.handle;
                DECLARE @deleted int = @@ROWCOUNT;
                COMMIT;
                SELECT @deleted;
                """);
            AddTime(command, "@now", now);
            AddInt(command, "@batch", batch);
            return (int)(await command.ExecuteScalarAsync(ct))!;
        },
        ct);

    /// <summary>
    /// Purges at most <paramref name="batch"/> threads in one transaction: those deleted by their user, and those without
    /// activity since <paramref name="inactiveBefore"/>. A thread with a running run waits for the next time (E04 §3.6 E2).
    /// </summary>
    /// <returns>Rows per entity of <see cref="ThreadContent.CountNames"/>.</returns>
    public Task<IReadOnlyList<KeyValuePair<string, int>>> PurgeThreadsAsync(DateTimeOffset now, DateTimeOffset inactiveBefore, int batch, CancellationToken ct) =>
        database.UseForJobAsync<IReadOnlyList<KeyValuePair<string, int>>>(
            SystemJob.ConversationPurge,
            async connection =>
            {
                await using var command = CommandOf(connection,
                    ThreadContent.Declare +
                    """
                    BEGIN TRANSACTION;
                    INSERT INTO @threads (tenant_id, thread_id)
                    SELECT TOP (@batch) h.tenant_id, h.thread_id FROM app.thread AS h WITH (UPDLOCK, READPAST)
                    WHERE h.purged_at IS NULL AND (h.deleted_at <= @now OR h.last_activity_at <= @inactive)
                      AND NOT EXISTS (SELECT 1 FROM app.run AS r WHERE r.thread_id = h.thread_id AND r.status = 'Running');
                    """ +
                    ThreadContent.Delete +
                    $"""

                    COMMIT;
                    SELECT {ThreadContent.SelectCounts};
                    """);
                AddTime(command, "@now", now);
                AddTime(command, "@inactive", inactiveBefore);
                AddInt(command, "@batch", batch);
                await using var reader = await command.ExecuteReaderAsync(ct);
                while (reader.FieldCount != ThreadContent.CountNames.Length && await reader.NextResultAsync(ct))
                {
                    // Statements before the last one may give results of their own.
                }

                await reader.ReadAsync(ct);
                return [.. ThreadContent.CountNames.Select((name, i) => new KeyValuePair<string, int>(name, reader.GetInt32(i)))];
            },
            ct);

    private static SqlCommand CommandOf(SqlConnection connection, string sql)
    {
        // Every caller passes a constant text.
#pragma warning disable CA2100
        return new SqlCommand(sql, connection) { CommandTimeout = TimeoutSeconds };
#pragma warning restore CA2100
    }
}
