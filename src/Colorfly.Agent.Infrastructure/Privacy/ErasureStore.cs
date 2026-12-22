using System.Data;
using Colorfly.Agent.Core.Privacy;
using Colorfly.Agent.Infrastructure.Conversations;
using Colorfly.Agent.Infrastructure.Runs;
using Microsoft.Data.SqlClient;
using static Colorfly.Agent.Infrastructure.Runs.AgentDatabase;

namespace Colorfly.Agent.Infrastructure.Privacy;

/// <summary>
/// The rows of one user of one tenant in the agent database, for the erasure (E15 UC-SEC-11). Every statement filters by
/// <c>tenant_id</c> and the user: it works within one tenant and needs no system connection (FR-SEC-009).
/// </summary>
internal sealed class ErasureStore(AgentDatabase database)
{
    /// <summary>An erasure of a user with years of history takes longer than a request.</summary>
    private const int TimeoutSeconds = 300;

    private const string CountSql =
        """
        SELECT
            (SELECT COUNT(*) FROM app.thread WHERE tenant_id = @tenant AND user_id = @user),
            (SELECT COUNT(*) FROM app.message WHERE tenant_id = @tenant AND user_id = @user),
            (SELECT COUNT(*) FROM app.conversation_summary WHERE tenant_id = @tenant AND user_id = @user),
            (SELECT COUNT(*) FROM app.last_query_spec WHERE tenant_id = @tenant AND user_id = @user),
            (SELECT COUNT(*) FROM app.result_set WHERE tenant_id = @tenant AND user_id = @user),
            (SELECT COUNT(*) FROM app.pii_token_map AS m JOIN app.thread AS t ON t.thread_id = m.thread_id AND t.tenant_id = m.tenant_id
             WHERE t.tenant_id = @tenant AND t.user_id = @user),
            (SELECT COUNT(*) FROM app.[file] WHERE tenant_id = @tenant AND user_id = @user),
            (SELECT COUNT(*) FROM app.confirmation WHERE tenant_id = @tenant AND user_id = @user),
            (SELECT COUNT(*) FROM app.contact WHERE tenant_id = @tenant AND user_id = @user),
            (SELECT COUNT(*) FROM app.schedule WHERE tenant_id = @tenant AND user_id = @user),
            (SELECT COUNT(*) FROM app.feedback WHERE tenant_id = @tenant AND user_id = @user),
            (SELECT COUNT(*) FROM app.delivery WHERE tenant_id = @tenant AND user_id = @user),
            (SELECT COUNT(*) FROM app.run WHERE tenant_id = @tenant AND user_id = @user),
            (SELECT COUNT(*) FROM app.voice_transcription WHERE tenant_id = @tenant AND user_id = @user),
            (SELECT COUNT(*) FROM app.tenant_user WHERE tenant_id = @tenant AND user_id = @user),
            (SELECT COUNT(*) FROM audit.audit_run WHERE tenant_id = @tenant AND user_id = @user),
            (SELECT COUNT(*) FROM audit.audit_event WHERE tenant_id = @tenant AND actor = @user);
        """;

    // The order of the columns of the last SELECT is that of IUserEraser.Entities.
    private const string EraseSql =
        ThreadContent.Declare +
        """
        DECLARE @contacts int, @schedules int, @feedback int, @deliveries int, @runs int, @voice int, @users int, @allFiles int, @moreConfirmations int;

        INSERT INTO @threads (tenant_id, thread_id) SELECT tenant_id, thread_id FROM app.thread WHERE tenant_id = @tenant AND user_id = @user;
        """ +
        ThreadContent.Delete +
        """

        UPDATE app.thread SET user_id = @pseudonym WHERE tenant_id = @tenant AND user_id = @user;

        -- Files of schedules belong to no thread. The rows stay for the deliveries that name them (E09 section 6); the
        -- hourly file purge deletes the bytes.
        UPDATE app.[file] SET user_id = @pseudonym, status = IIF(status = 'Deleted', status, 'Expired'), expires_at = IIF(expires_at < @now, expires_at, @now)
        WHERE tenant_id = @tenant AND user_id = @user;
        SET @allFiles = @@ROWCOUNT;

        DELETE FROM app.confirmation WHERE tenant_id = @tenant AND user_id = @user;
        SET @moreConfirmations = @@ROWCOUNT;

        DELETE FROM app.contact WHERE tenant_id = @tenant AND user_id = @user;
        SET @contacts = @@ROWCOUNT;

        -- Stopped and deleted in one: a planned occurrence finds no schedule any more.
        DELETE r FROM app.schedule_run AS r JOIN app.schedule AS s ON s.schedule_id = r.schedule_id WHERE s.tenant_id = @tenant AND s.user_id = @user;
        DELETE FROM app.schedule WHERE tenant_id = @tenant AND user_id = @user;
        SET @schedules = @@ROWCOUNT;

        -- The rating and the cause stay for the quality figures; the comment and the note of its review can hold personal data.
        UPDATE app.feedback SET comment = NULL, review_note = NULL, user_id = @pseudonym WHERE tenant_id = @tenant AND user_id = @user;
        SET @feedback = @@ROWCOUNT;

        -- Deliveries keep only the masked recipient and the status (E15 section 3.11 step 3); what has not gone yet never goes.
        INSERT INTO app.delivery_event (delivery_id, tenant_id, seq, at, from_status, to_status, source, detail)
        SELECT d.delivery_id, d.tenant_id, ISNULL((SELECT MAX(e.seq) FROM app.delivery_event AS e WHERE e.delivery_id = d.delivery_id), 0) + 1,
            @now, d.status, 'Cancelled', 'admin', N'user erased'
        FROM app.delivery AS d WHERE d.tenant_id = @tenant AND d.user_id = @user AND d.status IN ('Queued', 'RetryScheduled');
        UPDATE app.delivery
        SET user_id = @pseudonym, content_json = N'{}', last_error_message = NULL, updated_at = @now,
            status = IIF(status IN ('Queued', 'RetryScheduled'), 'Cancelled', status),
            status_reason = IIF(status IN ('Queued', 'RetryScheduled'), 'USER_ERASED', status_reason)
        WHERE tenant_id = @tenant AND user_id = @user;
        SET @deliveries = @@ROWCOUNT;

        UPDATE app.run SET user_id = @pseudonym WHERE tenant_id = @tenant AND user_id = @user;
        SET @runs = @@ROWCOUNT;

        UPDATE app.voice_transcription SET user_id = @pseudonym WHERE tenant_id = @tenant AND user_id = @user;
        SET @voice = @@ROWCOUNT;

        DELETE FROM app.tenant_user WHERE tenant_id = @tenant AND user_id = @user;
        SET @users = @@ROWCOUNT;

        MERGE app.erased_user WITH (HOLDLOCK) AS e
        USING (SELECT @tenant AS tenant_id, @pseudonym AS pseudonym) AS s ON e.tenant_id = s.tenant_id AND e.pseudonym = s.pseudonym
        WHEN MATCHED THEN UPDATE SET erased_at = @now, ticket = @ticket, erased_by = @by
        WHEN NOT MATCHED THEN INSERT (tenant_id, pseudonym, erased_at, ticket, erased_by) VALUES (@tenant, @pseudonym, @now, @ticket, @by);

        SELECT @purged, @messages, @summaries, @specs, @results, @pii, @allFiles, @confirmations + @moreConfirmations, @contacts, @schedules,
            @feedback, @deliveries, @runs, @voice, @users,
            (SELECT COUNT(*) FROM audit.audit_run WHERE tenant_id = @tenant AND user_id = @user),
            (SELECT COUNT(*) FROM audit.audit_event WHERE tenant_id = @tenant AND actor = @user);
        """;

    /// <summary>Rows per entity of <see cref="IUserEraser.Entities"/>, without a change.</summary>
    public Task<IReadOnlyList<KeyValuePair<string, int>>> CountAsync(Guid tenantId, string userId, CancellationToken ct) => database.UseAsync(
        tenantId,
        async connection =>
        {
            await using var command = CommandOf(connection, null, tenantId, userId, CountSql);
            return await ReadCountsAsync(command, ct);
        },
        ct);

    /// <summary>
    /// Erases in one transaction, which <paramref name="audit"/> must not fail: otherwise nothing is erased. A user with a
    /// running run is not erased: the run is asked to stop, and null comes back.
    /// </summary>
    public Task<IReadOnlyList<KeyValuePair<string, int>>?> EraseAsync(
        Guid tenantId, string userId, string pseudonym, string ticket, string by, DateTimeOffset now,
        Func<IReadOnlyList<KeyValuePair<string, int>>, Task> audit, CancellationToken ct) => database.UseAsync(
        tenantId,
        async connection =>
        {
            await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(ct);

            // The lock on the runs of the user keeps a new run from starting until the end (UPDLOCK, HOLDLOCK on IX_run_owner).
            await using (var command = CommandOf(connection, transaction, tenantId, userId,
                """
                UPDATE app.run WITH (HOLDLOCK) SET cancel_requested_at = COALESCE(cancel_requested_at, @now)
                WHERE tenant_id = @tenant AND user_id = @user AND status = 'Running';
                """))
            {
                AddTime(command, "@now", now);
                if (await command.ExecuteNonQueryAsync(ct) > 0)
                {
                    await transaction.CommitAsync(ct);
                    return null;
                }
            }

            IReadOnlyList<KeyValuePair<string, int>> counts;
            await using (var command = CommandOf(connection, transaction, tenantId, userId, EraseSql))
            {
                AddAnsi(command, "@pseudonym", 32, pseudonym);
                AddText(command, "@ticket", IUserEraser.MaxTicket, ticket);
                AddText(command, "@by", 128, by);
                AddTime(command, "@now", now);
                counts = await ReadCountsAsync(command, ct);
            }

            await audit(counts);
            await transaction.CommitAsync(CancellationToken.None);
            return counts;
        },
        ct);

    /// <summary>The pseudonyms of the erased users of a tenant and when each was erased.</summary>
    public Task<IReadOnlyDictionary<string, DateTimeOffset>> ErasedAsync(Guid tenantId, CancellationToken ct) => database.UseAsync<IReadOnlyDictionary<string, DateTimeOffset>>(
        tenantId,
        async connection =>
        {
            await using var command = new SqlCommand("SELECT pseudonym, erased_at FROM app.erased_user WHERE tenant_id = @tenant;", connection);
            command.Parameters.Add("@tenant", SqlDbType.UniqueIdentifier).Value = tenantId;
            await using var reader = await command.ExecuteReaderAsync(ct);
            var erased = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
            while (await reader.ReadAsync(ct))
            {
                erased[reader.GetString(0)] = new(DateTime.SpecifyKind(reader.GetDateTime(1), DateTimeKind.Utc));
            }

            return erased;
        },
        ct);

    private static SqlCommand CommandOf(SqlConnection connection, SqlTransaction? transaction, Guid tenantId, string userId, string sql)
    {
        // Every caller passes a constant text.
#pragma warning disable CA2100
        var command = new SqlCommand(sql, connection, transaction) { CommandTimeout = TimeoutSeconds };
#pragma warning restore CA2100
        command.Parameters.Add("@tenant", SqlDbType.UniqueIdentifier).Value = tenantId;
        AddText(command, "@user", IUserEraser.MaxUser, userId);
        return command;
    }

    private static async Task<IReadOnlyList<KeyValuePair<string, int>>> ReadCountsAsync(SqlCommand command, CancellationToken ct)
    {
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (reader.FieldCount != IUserEraser.Entities.Count && await reader.NextResultAsync(ct))
        {
            // Statements before the last one may give results of their own.
        }

        if (!await reader.ReadAsync(ct))
        {
            throw new InvalidOperationException("The erasure gave no counts.");
        }

        var counts = IUserEraser.Entities.Select((entity, i) => new KeyValuePair<string, int>(entity, reader.GetInt32(i))).ToList();
        while (await reader.NextResultAsync(ct))
        {
            // An error of a later statement comes here.
        }

        return counts;
    }
}
