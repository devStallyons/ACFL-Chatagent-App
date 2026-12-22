using System.Data;
using Colorfly.Agent.Core.Jobs;
using Colorfly.Agent.Core.Schedules;
using Colorfly.Agent.Infrastructure.Delivery;
using Colorfly.Agent.Infrastructure.Runs;
using Microsoft.Data.SqlClient;
using static Colorfly.Agent.Infrastructure.Runs.AgentDatabase;

namespace Colorfly.Agent.Infrastructure.Schedules;

/// <summary>A schedule as the service needs it. The recipient is a contact id only.</summary>
internal sealed record ScheduleRow(
    Guid Id, Guid TenantId, string UserId, string Role, string? ThreadId, string? RunId, string Title, string? Interpretation, string SpecJson, int Tier,
    string Rrule, string Tz, DateTime DtstartLocal, string Channel, string Format, string Language, Guid RecipientRef, string RecipientMasked, string Status,
    string? PauseReason, string? StopReason, string? ConfirmationId, DateTimeOffset? NextRunAt, DateTimeOffset? LastRunAt, int ConsecutiveFailures,
    DateTimeOffset CreatedAt);

internal sealed record ScheduleRunRow(
    Guid Id, Guid ScheduleId, Guid TenantId, DateTimeOffset PlannedAt, DateTimeOffset? StartedAt, string Outcome, string? ReasonCode, int RetryCount,
    DateTimeOffset? NextAttemptAt, int? RowCount, string? FileId, Guid? DeliveryId, string? RunId, string? DeliveryStatus);

/// <summary>A due schedule as the dispatcher sees it.</summary>
internal sealed record DueSchedule(Guid Id, Guid TenantId, string Rrule, string Tz, DateTimeOffset NextRunAt, int ConsecutiveFailures);

/// <summary>A schedule as the pause sync sees it (E11 §3.5).</summary>
/// <param name="UserBlocked">The owner has <c>tenant_user.status = Blocked</c>.</param>
internal sealed record PauseCandidate(
    Guid Id, Guid TenantId, string UserId, string? RunId, string Channel, int Tier, string Language, string Status, string? PauseReason, string Rrule,
    string Tz, bool UserBlocked);

/// <summary>What one tick does with a due schedule.</summary>
/// <param name="Missed">Occurrences recorded as Missed.</param>
/// <param name="Planned">The occurrence that runs, or null.</param>
/// <param name="NextRunAt">The next occurrence after all of them.</param>
/// <param name="Failed">The Missed ones make the schedule fail (BR-SCH-E11-09).</param>
internal sealed record DispatchPlan(IReadOnlyList<DateTimeOffset> Missed, DateTimeOffset? Planned, DateTimeOffset? NextRunAt, bool Failed);

/// <summary>The tables of E11 in the agent database (migration 0018).</summary>
internal sealed class ScheduleStore(AgentDatabase database)
{
    private const string Columns =
        "s.schedule_id, s.tenant_id, s.user_id, s.role, s.thread_id, s.run_id, s.title, s.interpretation, s.spec_json, s.tier, s.rrule, s.tz, s.dtstart_local, "
        + "s.channel, s.format, s.language, s.recipient_ref, s.recipient_masked, s.status, s.pause_reason, s.stop_reason, s.confirmation_id, s.next_run_at, "
        + "s.last_run_at, s.consecutive_failures, s.created_at";

    private const string RunColumns =
        "r.schedule_run_id, r.schedule_id, r.tenant_id, r.planned_at, r.started_at, r.outcome, r.reason_code, r.retry_count, r.next_attempt_at, r.row_count, "
        + "r.file_id, r.delivery_id, r.run_id, d.status";

    /// <summary>A Running occurrence that has not finished in this time is taken over (its instance has died).</summary>
    internal static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(15);

    /// <summary>An occurrence given to the queue that has not started in this time is given again.</summary>
    internal static readonly TimeSpan RequeueAfter = TimeSpan.FromMinutes(5);

    // ---- Drafts and decisions ----

    /// <summary>
    /// Stores the Draft and its card in one transaction, after the Drafts of the same thread were superseded (9c), unless a
    /// limit is reached (BR-SCH-E11-15).
    /// </summary>
    /// <returns>Null when a limit is reached, else the superseded Drafts.</returns>
    public Task<IReadOnlyList<Guid>?> InsertDraftAsync(
        ScheduleRow draft, ConfirmationRow card, int maxPerUser, int maxPerTenant, DateTimeOffset now, CancellationToken ct) => database.UseAsync(draft.TenantId,
        async connection =>
        {
            await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
            var superseded = new List<Guid>();
            if (draft.ThreadId is not null)
            {
                await using var stop = Sql(connection, transaction,
                    """
                    UPDATE c SET status = 'Expired', decided_at = @now
                    FROM app.confirmation AS c JOIN app.schedule AS s ON s.confirmation_id = c.confirmation_id
                    WHERE s.tenant_id = @tenant AND s.user_id = @user AND s.thread_id = @thread AND s.status = 'Draft' AND c.status = 'Pending';
                    UPDATE app.schedule SET status = 'Stopped', stop_reason = 'superseded', stopped_at = @now, updated_at = @now
                    OUTPUT inserted.schedule_id
                    WHERE tenant_id = @tenant AND user_id = @user AND thread_id = @thread AND status = 'Draft';
                    """);
                Owner(stop, draft.TenantId, draft.UserId);
                AddText(stop, "@thread", 64, draft.ThreadId);
                AddTime(stop, "@now", now);
                await using var reader = await stop.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    superseded.Add(reader.GetGuid(0));
                }
            }

            await using (var count = Sql(connection, transaction,
                $"""
                SELECT
                    (SELECT COUNT(*) FROM app.schedule AS s WITH (UPDLOCK, HOLDLOCK) LEFT JOIN app.confirmation AS c ON c.confirmation_id = s.confirmation_id
                     WHERE s.tenant_id = @tenant AND s.user_id = @user AND {NonTerminal}),
                    (SELECT COUNT(*) FROM app.schedule AS s WITH (UPDLOCK, HOLDLOCK) LEFT JOIN app.confirmation AS c ON c.confirmation_id = s.confirmation_id
                     WHERE s.tenant_id = @tenant AND {NonTerminal});
                """))
            {
                Owner(count, draft.TenantId, draft.UserId);
                AddTime(count, "@now", now);
                await using var reader = await count.ExecuteReaderAsync(ct);
                await reader.ReadAsync(ct);
                if (reader.GetInt32(0) >= maxPerUser || reader.GetInt32(1) >= maxPerTenant)
                {
                    await reader.CloseAsync();
                    await transaction.RollbackAsync(ct);
                    return null;
                }
            }

            await using (var insert = Sql(connection, transaction,
                """
                INSERT INTO app.confirmation (confirmation_id, tenant_id, user_id, role, run_id, thread_id, kind, payload_json, status, created_at, expires_at)
                VALUES (@confirmation, @tenant, @user, @role, @run, @thread, @kind, @payload, 'Pending', @now, @expires);
                INSERT INTO app.schedule (schedule_id, tenant_id, user_id, role, thread_id, run_id, title, interpretation, spec_json, tier, rrule, tz, dtstart_local,
                    channel, format, language, recipient_ref, recipient_masked, status, confirmation_id, created_at, updated_at)
                VALUES (@id, @tenant, @user, @role, @thread, @run, @title, @interpretation, @spec, @tier, @rrule, @tz, @dtstart,
                    @channel, @format, @language, @recipient, @masked, 'Draft', @confirmation, @now, @now);
                """))
            {
                Owner(insert, draft.TenantId, draft.UserId);
                Guid(insert, "@id", draft.Id);
                AddAnsi(insert, "@role", 16, draft.Role);
                AddText(insert, "@thread", 64, draft.ThreadId);
                AddText(insert, "@run", 64, draft.RunId);
                AddText(insert, "@title", 200, draft.Title);
                AddText(insert, "@interpretation", 500, draft.Interpretation);
                AddText(insert, "@spec", -1, draft.SpecJson);
                insert.Parameters.Add("@tier", SqlDbType.TinyInt).Value = draft.Tier;
                AddAnsi(insert, "@rrule", 256, draft.Rrule);
                AddAnsi(insert, "@tz", 64, draft.Tz);
                insert.Parameters.Add(new SqlParameter("@dtstart", SqlDbType.DateTime2) { Scale = 0, Value = draft.DtstartLocal });
                AddAnsi(insert, "@channel", 10, draft.Channel);
                AddAnsi(insert, "@format", 8, draft.Format);
                AddAnsi(insert, "@language", 8, draft.Language);
                Guid(insert, "@recipient", draft.RecipientRef);
                AddText(insert, "@masked", 64, draft.RecipientMasked);
                AddAnsi(insert, "@confirmation", 30, card.Id);
                AddAnsi(insert, "@kind", 16, card.Kind);
                AddText(insert, "@payload", -1, card.PayloadJson);
                AddTime(insert, "@now", now);
                AddTime(insert, "@expires", card.ExpiresAt);
                await insert.ExecuteNonQueryAsync(ct);
            }

            await transaction.CommitAsync(ct);
            return (IReadOnlyList<Guid>?)superseded;
        },
        ct);

    /// <summary>Approved card and Active schedule together, or nothing when another request was faster or the card has expired.</summary>
    public Task<bool> ActivateAsync(Guid tenantId, string confirmationId, Guid scheduleId, DateTimeOffset nextRunAt, string resultJson, DateTimeOffset now, CancellationToken ct) =>
        database.UseAsync(tenantId,
            async connection =>
            {
                await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
                await using var command = Sql(connection, transaction,
                    """
                    UPDATE app.confirmation SET status = 'Approved', decided_at = @now, result_json = @result
                    WHERE confirmation_id = @confirmation AND status = 'Pending' AND expires_at > @now;
                    IF @@ROWCOUNT = 1
                        UPDATE app.schedule SET status = 'Active', confirmed_at = @now, next_run_at = @next, updated_at = @now
                        WHERE schedule_id = @id AND status = 'Draft';
                    SELECT @@ROWCOUNT;
                    """);
                AddAnsi(command, "@confirmation", 30, confirmationId);
                Guid(command, "@id", scheduleId);
                AddText(command, "@result", -1, resultJson);
                AddTime(command, "@next", nextRunAt);
                AddTime(command, "@now", now);
                var done = (int)(await command.ExecuteScalarAsync(ct))! == 1;
                if (done)
                {
                    await transaction.CommitAsync(ct);
                }
                else
                {
                    await transaction.RollbackAsync(ct);
                }

                return done;
            },
            ct);

    /// <summary>Approves a card of kind <c>stopSchedule</c> and stops its schedules of the owner, or nothing when it was not pending.</summary>
    public Task<bool> ApproveStopAsync(string confirmationId, Guid tenantId, string userId, IReadOnlyList<Guid> scheduleIds, DateTimeOffset now, CancellationToken ct) =>
        database.UseAsync(
            tenantId,
            async connection =>
            {
                await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
                await using (var command = Sql(connection, transaction,
                    "UPDATE app.confirmation SET status = 'Approved', decided_at = @now, result_json = '{}' WHERE confirmation_id = @confirmation AND status = 'Pending' AND expires_at > @now;"))
                {
                    AddAnsi(command, "@confirmation", 30, confirmationId);
                    AddTime(command, "@now", now);
                    if (await command.ExecuteNonQueryAsync(ct) == 0)
                    {
                        await transaction.RollbackAsync(ct);
                        return false;
                    }
                }

                await StopAsync(connection, transaction, tenantId, userId, scheduleIds, StopReasons.UserChat, now, ct);
                await transaction.CommitAsync(ct);
                return true;
            },
            ct);

    /// <summary>Stops schedules of the owner that are not stopped yet; Drafts too when <paramref name="drafts"/>.</summary>
    /// <returns>The schedules that were stopped now.</returns>
    public Task<IReadOnlyList<Guid>> StopAsync(Guid tenantId, string? userId, IReadOnlyList<Guid> scheduleIds, string reason, DateTimeOffset now, CancellationToken ct, bool drafts = false) =>
        database.UseAsync(tenantId, connection => StopAsync(connection, null, tenantId, userId, scheduleIds, reason, now, ct, drafts), ct);

    /// <summary>The Drafts whose card has expired (9b): Stopped with <c>draft_expired</c>, and the card Expired.</summary>
    public Task<IReadOnlyList<(Guid Id, Guid TenantId, string UserId)>> ExpireDraftsAsync(AgentDbScope scope, DateTimeOffset now, CancellationToken ct) => database.UseAsync(scope,
        async connection =>
        {
            await using var command = Sql(connection, null,
                """
                UPDATE c SET status = 'Expired', decided_at = @now
                FROM app.confirmation AS c JOIN app.schedule AS s ON s.confirmation_id = c.confirmation_id
                WHERE s.status = 'Draft' AND c.status = 'Pending' AND c.expires_at <= @now;
                UPDATE s SET status = 'Stopped', stop_reason = 'draft_expired', stopped_at = @now, updated_at = @now
                OUTPUT inserted.schedule_id, inserted.tenant_id, inserted.user_id
                FROM app.schedule AS s JOIN app.confirmation AS c ON c.confirmation_id = s.confirmation_id
                WHERE s.status = 'Draft' AND c.status IN ('Expired', 'Rejected');
                """);
            AddTime(command, "@now", now);
            var rows = new List<(Guid, Guid, string)>();
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                rows.Add((reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2)));
            }

            return (IReadOnlyList<(Guid, Guid, string)>)rows;
        },
        ct);

    /// <summary>Active and Paused schedules of the user and of the tenant, without <paramref name="except"/>.</summary>
    public Task<(int User, int Tenant)> CountActiveAsync(Guid tenantId, string userId, Guid except, CancellationToken ct) => database.UseAsync(
        tenantId,
        async connection =>
        {
            await using var command = Sql(connection, null,
                """
                SELECT
                    (SELECT COUNT(*) FROM app.schedule WHERE tenant_id = @tenant AND user_id = @user AND status IN ('Active', 'Paused') AND schedule_id <> @id),
                    (SELECT COUNT(*) FROM app.schedule WHERE tenant_id = @tenant AND status IN ('Active', 'Paused') AND schedule_id <> @id);
                """);
            Owner(command, tenantId, userId);
            Guid(command, "@id", except);
            await using var reader = await command.ExecuteReaderAsync(ct);
            await reader.ReadAsync(ct);
            return (reader.GetInt32(0), reader.GetInt32(1));
        },
        ct);

    // ---- Reading ----

    public Task<ScheduleRow?> GetAsync(Guid tenantId, Guid id, CancellationToken ct) => database.UseAsync(tenantId,
        async connection => (await ReadAsync(connection, "s.schedule_id = @id", command => Guid(command, "@id", id), ct)).FirstOrDefault(), ct);

    /// <summary>A schedule of the owner; null for one of anybody else.</summary>
    public Task<ScheduleRow?> GetOwnAsync(Guid tenantId, string userId, Guid id, CancellationToken ct) => database.UseAsync(
        tenantId,
        async connection => (await ReadAsync(connection, "s.schedule_id = @id AND s.tenant_id = @tenant AND s.user_id = @user", command =>
        {
            Guid(command, "@id", id);
            Owner(command, tenantId, userId);
        }, ct)).FirstOrDefault(),
        ct);

    public Task<IReadOnlyList<ScheduleRow>> ListOwnAsync(Guid tenantId, string userId, IReadOnlyList<string> statuses, CancellationToken ct) => database.UseAsync(
        tenantId,
        async connection => (IReadOnlyList<ScheduleRow>)await ReadAsync(
            connection,
            $"s.tenant_id = @tenant AND s.user_id = @user AND s.status IN ({string.Join(", ", statuses.Select(status => $"'{status}'"))})",
            command => Owner(command, tenantId, userId),
            ct),
        ct);

    /// <summary>The newest runs of a schedule with the status of their delivery.</summary>
    public Task<IReadOnlyList<ScheduleRunRow>> LastRunsAsync(Guid tenantId, Guid scheduleId, int count, CancellationToken ct) => database.UseAsync(tenantId,
        async connection =>
        {
            await using var command = Sql(connection, null,
                $"SELECT TOP (@count) {RunColumns} FROM app.schedule_run AS r LEFT JOIN app.delivery AS d ON d.delivery_id = r.delivery_id WHERE r.schedule_id = @id ORDER BY r.planned_at DESC;");
            Guid(command, "@id", scheduleId);
            AddInt(command, "@count", count);
            return (IReadOnlyList<ScheduleRunRow>)await ReadRunsAsync(command, ct);
        },
        ct);

    public Task<ScheduleRunRow?> GetRunAsync(Guid tenantId, Guid runId, CancellationToken ct) => database.UseAsync(tenantId,
        async connection =>
        {
            await using var command = Sql(connection, null,
                $"SELECT {RunColumns} FROM app.schedule_run AS r LEFT JOIN app.delivery AS d ON d.delivery_id = r.delivery_id WHERE r.schedule_run_id = @id;");
            Guid(command, "@id", runId);
            return (await ReadRunsAsync(command, ct)).FirstOrDefault();
        },
        ct);

    /// <summary>Status and last role of a user in <c>app.tenant_user</c>; null when the user was never seen.</summary>
    public Task<(string Status, string LastRole)?> TenantUserAsync(Guid tenantId, string userId, CancellationToken ct) => database.UseAsync(
        tenantId,
        async connection =>
        {
            await using var command = Sql(connection, null, "SELECT status, last_role FROM app.tenant_user WHERE tenant_id = @tenant AND user_id = @user;");
            Owner(command, tenantId, userId);
            await using var reader = await command.ExecuteReaderAsync(ct);
            return await reader.ReadAsync(ct) ? (reader.GetString(0), reader.GetString(1)) : ((string, string)?)null;
        },
        ct);

    // ---- Dispatching (UC-SCH-03 steps 1-2) ----

    /// <summary>
    /// Claims due Active schedules with row locks that other instances skip, records their occurrences as the plan says,
    /// moves <c>next_run_at</c> on, and abandons retries that the new occurrence overtakes (BR-SCH-E11-13). One
    /// transaction for all.
    /// </summary>
    /// <returns>The occurrences that are to run now.</returns>
    public Task<IReadOnlyList<Guid>> DispatchAsync(SystemJob job, DateTimeOffset now, int batch, Func<DueSchedule, DispatchPlan> plan, CancellationToken ct) => database.UseForJobAsync(job,
        async connection =>
        {
            await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
            var due = new List<DueSchedule>();
            await using (var select = Sql(connection, transaction,
                """
                SELECT TOP (@batch) schedule_id, tenant_id, rrule, tz, next_run_at, consecutive_failures
                FROM app.schedule WITH (UPDLOCK, READPAST, ROWLOCK)
                WHERE status = 'Active' AND next_run_at <= @now
                ORDER BY next_run_at;
                """))
            {
                AddInt(select, "@batch", batch);
                AddTime(select, "@now", now);
                await using var reader = await select.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    due.Add(new(reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetString(3), Utc(reader, 4)!.Value, reader.GetInt32(5)));
                }
            }

            var planned = new List<Guid>();
            foreach (var schedule in due)
            {
                var steps = plan(schedule);
                foreach (var missed in steps.Missed)
                {
                    await using var insert = Sql(connection, transaction,
                        """
                        INSERT INTO app.schedule_run (schedule_run_id, schedule_id, tenant_id, planned_at, finished_at, outcome, reason_code)
                        SELECT @run, @id, @tenant, @planned, @now, 'Missed', 'MISFIRE_WINDOW_EXCEEDED'
                        WHERE NOT EXISTS (SELECT 1 FROM app.schedule_run WHERE schedule_id = @id AND planned_at = @planned);
                        """);
                    Guid(insert, "@run", System.Guid.NewGuid());
                    Guid(insert, "@id", schedule.Id);
                    Guid(insert, "@tenant", schedule.TenantId);
                    AddTime(insert, "@planned", missed);
                    AddTime(insert, "@now", now);
                    await insert.ExecuteNonQueryAsync(ct);
                }

                if (steps.Planned is { } at)
                {
                    var runId = System.Guid.NewGuid();
                    await using var insert = Sql(connection, transaction,
                        """
                        UPDATE app.schedule_run SET outcome = 'Failed', reason_code = 'SUPERSEDED_BY_NEXT', finished_at = @now
                        WHERE schedule_id = @id AND outcome = 'Retrying';
                        INSERT INTO app.schedule_run (schedule_run_id, schedule_id, tenant_id, planned_at, queued_at, outcome)
                        SELECT @run, @id, @tenant, @planned, @now, 'Planned'
                        WHERE NOT EXISTS (SELECT 1 FROM app.schedule_run WHERE schedule_id = @id AND planned_at = @planned);
                        SELECT @@ROWCOUNT;
                        """);
                    Guid(insert, "@run", runId);
                    Guid(insert, "@id", schedule.Id);
                    Guid(insert, "@tenant", schedule.TenantId);
                    AddTime(insert, "@planned", at);
                    AddTime(insert, "@now", now);
                    if ((int)(await insert.ExecuteScalarAsync(ct))! == 1)
                    {
                        planned.Add(runId);
                    }
                }

                await using var update = Sql(connection, transaction,
                    """
                    UPDATE app.schedule SET next_run_at = @next, updated_at = @now, consecutive_failures = consecutive_failures + @missed,
                        status = CASE WHEN @failed = 1 THEN 'Failed' ELSE status END
                    WHERE schedule_id = @id;
                    """);
                Guid(update, "@id", schedule.Id);
                Time(update, "@next", steps.NextRunAt);
                AddInt(update, "@missed", steps.Missed.Count);
                AddBit(update, "@failed", steps.Failed);
                AddTime(update, "@now", now);
                await update.ExecuteNonQueryAsync(ct);
            }

            await transaction.CommitAsync(ct);
            return (IReadOnlyList<Guid>)planned;
        },
        ct);

    /// <summary>
    /// Occurrences to give to the queue again: Planned ones that have waited too long, retries that are due, and Running ones
    /// whose instance has died. Marks them as queued now.
    /// </summary>
    public Task<IReadOnlyList<Guid>> TakeWaitingAsync(SystemJob job, DateTimeOffset now, CancellationToken ct) => database.UseForJobAsync(job,
        async connection =>
        {
            await using var command = Sql(connection, null,
                """
                UPDATE TOP (500) app.schedule_run WITH (READPAST) SET queued_at = @now
                OUTPUT inserted.schedule_run_id
                WHERE (outcome = 'Planned' AND (queued_at IS NULL OR queued_at <= @requeue))
                   OR (outcome = 'Retrying' AND next_attempt_at <= @now AND (queued_at IS NULL OR queued_at < next_attempt_at OR queued_at <= @requeue))
                   OR (outcome = 'Running' AND started_at <= @stale AND (queued_at IS NULL OR queued_at <= @requeue));
                """);
            AddTime(command, "@now", now);
            AddTime(command, "@requeue", now - RequeueAfter);
            AddTime(command, "@stale", now - StaleAfter);
            var ids = new List<Guid>();
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                ids.Add(reader.GetGuid(0));
            }

            return (IReadOnlyList<Guid>)ids;
        },
        ct);

    // ---- One occurrence (UC-SCH-03 steps 3-11) ----

    /// <summary>
    /// Planned, due Retrying or stale Running → Running, for exactly one worker (FR-SCH-009). Null when another worker has it
    /// or it is finished.
    /// </summary>
    public Task<ScheduleRunRow?> ClaimAsync(SystemJob job, Guid runId, string agentRunId, DateTimeOffset now, CancellationToken ct) => database.UseForJobAsync(job,
        async connection =>
        {
            await using var command = Sql(connection, null,
                $"""
                DECLARE @claimed int;
                UPDATE app.schedule_run SET outcome = 'Running', started_at = @now, run_id = @agentRun
                WHERE schedule_run_id = @id
                  AND (outcome = 'Planned' OR (outcome = 'Retrying' AND next_attempt_at <= @now) OR (outcome = 'Running' AND started_at <= @stale));
                SET @claimed = @@ROWCOUNT;
                SELECT {RunColumns} FROM app.schedule_run AS r LEFT JOIN app.delivery AS d ON d.delivery_id = r.delivery_id
                WHERE r.schedule_run_id = @id AND @claimed = 1;
                """);
            Guid(command, "@id", runId);
            AddText(command, "@agentRun", 64, agentRunId);
            AddTime(command, "@now", now);
            AddTime(command, "@stale", now - StaleAfter);
            return (await ReadRunsAsync(command, ct)).FirstOrDefault();
        },
        ct);

    /// <summary>A transient failure: Retrying with the time of the next attempt (BR-SCH-E11-13).</summary>
    public Task RetryAsync(Guid tenantId, Guid runId, string reason, DateTimeOffset nextAttempt, CancellationToken ct) => database.UseAsync(tenantId,
        async connection =>
        {
            await using var command = Sql(connection, null,
                """
                UPDATE app.schedule_run SET outcome = 'Retrying', reason_code = @reason, retry_count = retry_count + 1, next_attempt_at = @next
                WHERE schedule_run_id = @id AND outcome = 'Running';
                """);
            Guid(command, "@id", runId);
            AddAnsi(command, "@reason", 40, reason);
            AddTime(command, "@next", nextAttempt);
            return await command.ExecuteNonQueryAsync(ct);
        },
        ct);

    /// <summary>
    /// A final outcome, and its effect on the schedule: a success resets the count of failures, a failure, skip or miss
    /// adds one, and the last allowed one fails the schedule (BR-SCH-E11-09).
    /// </summary>
    /// <returns>True when this outcome has failed the schedule.</returns>
    public Task<bool> FinishAsync(ScheduleRunRow run, string outcome, string? reason, RunResult result, int autoFailAfter, DateTimeOffset now, CancellationToken ct) =>
        database.UseAsync(run.TenantId,
            async connection =>
            {
                await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
                await using (var command = Sql(connection, transaction,
                    """
                    UPDATE app.schedule_run SET outcome = @outcome, reason_code = @reason, finished_at = @now, row_count = @rows, truncated = @truncated,
                        file_id = @file, delivery_id = @delivery, next_attempt_at = NULL
                    WHERE schedule_run_id = @id AND outcome = 'Running';
                    """))
                {
                    Guid(command, "@id", run.Id);
                    AddAnsi(command, "@outcome", 16, outcome);
                    AddAnsi(command, "@reason", 40, reason);
                    AddTime(command, "@now", now);
                    AddInt(command, "@rows", result.Rows);
                    AddBit(command, "@truncated", result.Truncated);
                    AddAnsi(command, "@file", 30, result.FileId);
                    Guid(command, "@delivery", result.DeliveryId);
                    if (await command.ExecuteNonQueryAsync(ct) == 0)
                    {
                        await transaction.RollbackAsync(ct);
                        return false;
                    }
                }

                var counts = outcome is ScheduleRunOutcomes.Failed or ScheduleRunOutcomes.Skipped;
                var resets = outcome is ScheduleRunOutcomes.Delivered or ScheduleRunOutcomes.NoData;
                await using var schedule = Sql(connection, transaction,
                    """
                    UPDATE app.schedule SET last_run_at = @now, updated_at = @now,
                        consecutive_failures = CASE WHEN @resets = 1 THEN 0 WHEN @counts = 1 THEN consecutive_failures + 1 ELSE consecutive_failures END,
                        status = CASE WHEN @counts = 1 AND status = 'Active' AND consecutive_failures + 1 >= @limit THEN 'Failed' ELSE status END
                    OUTPUT inserted.status, deleted.status
                    WHERE schedule_id = @id;
                    DELETE FROM app.schedule_run
                    WHERE schedule_id = @id AND outcome NOT IN ('Planned', 'Running', 'Retrying')
                      AND schedule_run_id NOT IN (SELECT TOP (10) schedule_run_id FROM app.schedule_run WHERE schedule_id = @id ORDER BY planned_at DESC);
                    """);
                Guid(schedule, "@id", run.ScheduleId);
                AddBit(schedule, "@resets", resets);
                AddBit(schedule, "@counts", counts);
                AddInt(schedule, "@limit", autoFailAfter);
                AddTime(schedule, "@now", now);
                var failedNow = false;
                await using (var reader = await schedule.ExecuteReaderAsync(ct))
                {
                    if (await reader.ReadAsync(ct))
                    {
                        failedNow = reader.GetString(0) == ScheduleStatuses.Failed && reader.GetString(1) != ScheduleStatuses.Failed;
                    }
                }

                await transaction.CommitAsync(ct);
                return failedNow;
            },
            ct);

    /// <summary>
    /// The run of the agent that the query of an occurrence belongs to, in the thread of the schedule. It is stored as
    /// finished at once: the thread may have a running chat run, and one thread has only one running run.
    /// </summary>
    public Task InsertAgentRunAsync(string runId, string threadId, Guid tenantId, string userId, string role, string instance, DateTimeOffset now, CancellationToken ct) =>
        database.UseAsync(
            tenantId,
            async connection =>
            {
                await using var command = Sql(connection, null,
                    """
                    IF NOT EXISTS (SELECT 1 FROM app.run WHERE run_id = @run)
                        INSERT INTO app.run (run_id, thread_id, tenant_id, user_id, role, client, input_mode, status, outcome, started_at, ended_at, instance_id)
                        VALUES (@run, @thread, @tenant, @user, @role, 'scheduler', 'text', 'Finished', 'scheduled', @now, @now, @instance);
                    """);
                Owner(command, tenantId, userId);
                AddText(command, "@run", 64, runId);
                AddText(command, "@thread", 64, threadId);
                AddAnsi(command, "@role", 16, role);
                AddAnsi(command, "@instance", 64, instance);
                AddTime(command, "@now", now);
                return await command.ExecuteNonQueryAsync(ct);
            },
            ct);

    // ---- Unsubscribe (E10) ----

    /// <summary>Email schedules of the contact that are not stopped: Stopped with <c>unsubscribed</c> (one) or <c>opted_out</c> (WhatsApp, all).</summary>
    public Task<IReadOnlyList<Guid>> StopForContactAsync(Guid tenantId, Guid? scheduleId, Guid contactId, string channel, string reason, DateTimeOffset now, CancellationToken ct) =>
        database.UseAsync(
            tenantId,
            async connection =>
            {
                await using var command = Sql(connection, null,
                    """
                    UPDATE app.schedule SET status = 'Stopped', stop_reason = @reason, stopped_at = @now, updated_at = @now
                    OUTPUT inserted.schedule_id
                    WHERE tenant_id = @tenant AND recipient_ref = @contact AND channel = @channel AND (@id IS NULL OR schedule_id = @id)
                      AND status IN ('Draft', 'Active', 'Paused', 'Failed');
                    """);
                Guid(command, "@tenant", tenantId);
                Guid(command, "@id", scheduleId);
                Guid(command, "@contact", contactId);
                AddAnsi(command, "@channel", 10, channel);
                AddAnsi(command, "@reason", 32, reason);
                AddTime(command, "@now", now);
                var ids = new List<Guid>();
                await using var reader = await command.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    ids.Add(reader.GetGuid(0));
                }

                return (IReadOnlyList<Guid>)ids;
            },
            ct);

    // ---- System-driven pause and resume (E11 §3.5) ----

    /// <summary>
    /// Active schedules, and those Paused by a cause of §3.5, of one tenant (or all) and one user (or all), with whether
    /// their owner is blocked. Draft, Stopped and Failed are never read.
    /// </summary>
    public Task<IReadOnlyList<PauseCandidate>> PauseCandidatesAsync(SystemJob job, Guid? tenantId, string? userId, CancellationToken ct) => database.UseAsync(tenantId is { } one ? AgentDbScope.Tenant(one) : job,
        async connection =>
        {
            await using var command = Sql(connection, null,
                $"""
                SELECT s.schedule_id, s.tenant_id, s.user_id, s.run_id, s.channel, s.tier, s.language, s.status, s.pause_reason, s.rrule, s.tz,
                    CAST(IIF(u.status = 'Blocked', 1, 0) AS bit)
                FROM app.schedule AS s
                LEFT JOIN app.tenant_user AS u ON u.tenant_id = s.tenant_id AND u.user_id = s.user_id
                WHERE (s.status = 'Active' OR (s.status = 'Paused' AND s.pause_reason IN ({string.Join(", ", PauseReasons.All.Select(reason => $"'{reason}'"))})))
                  AND (@tenant IS NULL OR s.tenant_id = @tenant) AND (@user IS NULL OR s.user_id = @user);
                """);
            Guid(command, "@tenant", tenantId);
            AddText(command, "@user", 128, userId);
            var rows = new List<PauseCandidate>();
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                rows.Add(new(
                    reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), Text(reader, 3), reader.GetString(4), reader.GetByte(5), reader.GetString(6),
                    reader.GetString(7), Text(reader, 8), reader.GetString(9), reader.GetString(10), reader.GetBoolean(11)));
            }

            return (IReadOnlyList<PauseCandidate>)rows;
        },
        ct);

    /// <summary>
    /// Active → Paused, or Paused for another reason, when the schedule is still as it was read: two instances, or a stop
    /// at the same moment, change it only once.
    /// </summary>
    /// <returns>True when this call changed it.</returns>
    public Task<bool> PauseAsync(PauseCandidate schedule, string reason, DateTimeOffset now, CancellationToken ct) => database.UseAsync(schedule.TenantId,
        async connection =>
        {
            await using var command = Sql(connection, null,
                """
                UPDATE app.schedule SET status = 'Paused', pause_reason = @reason, updated_at = @now
                WHERE schedule_id = @id AND status = @status AND ISNULL(pause_reason, '') = ISNULL(@from, '') AND status IN ('Active', 'Paused');
                """);
            Guid(command, "@id", schedule.Id);
            AddAnsi(command, "@status", 10, schedule.Status);
            AddAnsi(command, "@from", 32, schedule.PauseReason);
            AddAnsi(command, "@reason", 32, reason);
            AddTime(command, "@now", now);
            return await command.ExecuteNonQueryAsync(ct) == 1;
        },
        ct);

    /// <summary>Paused → Active with the next occurrence after now, no catch-up (§3.5), when still Paused for the same reason.</summary>
    /// <returns>True when this call changed it.</returns>
    public Task<bool> ResumeAsync(PauseCandidate schedule, DateTimeOffset? next, DateTimeOffset now, CancellationToken ct) => database.UseAsync(schedule.TenantId,
        async connection =>
        {
            await using var command = Sql(connection, null,
                """
                UPDATE app.schedule SET status = 'Active', pause_reason = NULL, next_run_at = @next, updated_at = @now
                WHERE schedule_id = @id AND status = 'Paused' AND pause_reason = @from;
                """);
            Guid(command, "@id", schedule.Id);
            AddAnsi(command, "@from", 32, schedule.PauseReason);
            Time(command, "@next", next);
            AddTime(command, "@now", now);
            return await command.ExecuteNonQueryAsync(ct) == 1;
        },
        ct);

    // ---- Helpers ----

    /// <summary>Draft with a card that can still be approved, Active or Paused: what counts toward the limits.</summary>
    private const string NonTerminal = "(s.status IN ('Active', 'Paused') OR (s.status = 'Draft' AND c.status = 'Pending' AND c.expires_at > @now))";

    private static async Task<IReadOnlyList<Guid>> StopAsync(
        SqlConnection connection, SqlTransaction? transaction, Guid tenantId, string? userId, IReadOnlyList<Guid> ids, string reason, DateTimeOffset now, CancellationToken ct,
        bool drafts = false)
    {
        var stopped = new List<Guid>();
        foreach (var id in ids)
        {
            await using var command = Sql(connection, transaction,
                $"""
                UPDATE app.schedule SET status = 'Stopped', stop_reason = @reason, stopped_at = @now, updated_at = @now
                OUTPUT inserted.schedule_id
                WHERE schedule_id = @id AND tenant_id = @tenant AND (@user IS NULL OR user_id = @user)
                  AND status IN ('Active', 'Paused', 'Failed'{(drafts ? ", 'Draft'" : "")});
                """);
            Guid(command, "@id", id);
            Owner(command, tenantId, userId);
            AddAnsi(command, "@reason", 32, reason);
            AddTime(command, "@now", now);
            if (await command.ExecuteScalarAsync(ct) is Guid done)
            {
                stopped.Add(done);
            }
        }

        return stopped;
    }

    private static async Task<List<ScheduleRow>> ReadAsync(SqlConnection connection, string where, Action<SqlCommand> parameters, CancellationToken ct)
    {
        await using var command = Sql(connection, null, $"SELECT {Columns} FROM app.schedule AS s WHERE {where} ORDER BY s.created_at;");
        parameters(command);
        var rows = new List<ScheduleRow>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            rows.Add(new(
                reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetString(3), Text(reader, 4), Text(reader, 5), reader.GetString(6), Text(reader, 7),
                reader.GetString(8), reader.GetByte(9), reader.GetString(10), reader.GetString(11), reader.GetDateTime(12), reader.GetString(13), reader.GetString(14),
                reader.GetString(15), reader.GetGuid(16), reader.GetString(17), reader.GetString(18), Text(reader, 19), Text(reader, 20), Text(reader, 21),
                Utc(reader, 22), Utc(reader, 23), reader.GetInt32(24), Utc(reader, 25)!.Value));
        }

        return rows;
    }

    private static async Task<List<ScheduleRunRow>> ReadRunsAsync(SqlCommand command, CancellationToken ct)
    {
        var rows = new List<ScheduleRunRow>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        do
        {
            while (await reader.ReadAsync(ct))
            {
                rows.Add(new(
                    reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2), Utc(reader, 3)!.Value, Utc(reader, 4), reader.GetString(5), Text(reader, 6),
                    reader.GetByte(7), Utc(reader, 8), reader.IsDBNull(9) ? null : reader.GetInt32(9), Text(reader, 10), reader.IsDBNull(11) ? null : reader.GetGuid(11),
                    Text(reader, 12), Text(reader, 13)));
            }
        }
        while (await reader.NextResultAsync(ct));

        return rows;
    }

    private static void Owner(SqlCommand command, Guid tenantId, string? userId)
    {
        Guid(command, "@tenant", tenantId);
        AddText(command, "@user", 128, userId);
    }

    private static string? Text(SqlDataReader reader, int i) => reader.IsDBNull(i) ? null : reader.GetString(i);

    private static DateTimeOffset? Utc(SqlDataReader reader, int i) =>
        reader.IsDBNull(i) ? null : new DateTimeOffset(DateTime.SpecifyKind(reader.GetDateTime(i), DateTimeKind.Utc));

    private static void Guid(SqlCommand command, string name, System.Guid? value) =>
        command.Parameters.Add(name, SqlDbType.UniqueIdentifier).Value = (object?)value ?? DBNull.Value;

    private static void Time(SqlCommand command, string name, DateTimeOffset? value) =>
        command.Parameters.Add(new SqlParameter(name, SqlDbType.DateTime2) { Scale = 3, Value = (object?)value?.UtcDateTime ?? DBNull.Value });

    // Every caller passes a constant text or one built from constants.
#pragma warning disable CA2100
    private static SqlCommand Sql(SqlConnection connection, SqlTransaction? transaction, string sql) => new(sql, connection, transaction);
#pragma warning restore CA2100
}

/// <summary>What an occurrence has produced.</summary>
internal sealed record RunResult(int? Rows, bool Truncated, string? FileId, Guid? DeliveryId)
{
    public static RunResult None { get; } = new(null, false, null, null);
}
