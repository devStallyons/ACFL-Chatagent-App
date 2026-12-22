using System.Data;
using Colorfly.Agent.Core.Runs;
using Colorfly.Agent.Infrastructure.Runs;
using Microsoft.Data.SqlClient;
using static Colorfly.Agent.Infrastructure.Runs.AgentDatabase;

namespace Colorfly.Agent.Infrastructure.Exports;

/// <summary>
/// The background exports in <c>app.[file]</c> (script 0029): a row with status Pending and the <c>job_*</c> columns.
/// Every call works on the connection of the tenant of the file: the job knows its tenant (FR-SEC-009).
/// </summary>
internal sealed class ExportJobStore(AgentDatabase database)
{
    /// <summary>Notes a file that a job will make.</summary>
    /// <returns>False when the user has made too many files within the last hour.</returns>
    public Task<bool> TryAddAsync(RunContext run, NewFile file, PendingJob job, int maxPerHour, CancellationToken ct) => database.UseAsync(
        run.Caller,
        async connection =>
        {
            await using var command = Command(connection, null, run.Caller,
                """
                INSERT INTO app.[file]
                    (file_id, tenant_id, user_id, run_id, result_handle, format, name, mime, storage_ref, tier, contains_pii, language, status, created_at, expires_at,
                     job_role, job_client, job_include_chart, job_mask_pii, job_today, job_wait_until)
                SELECT @id, @tenant, @user, @run, @handle, @format, @name, @mime, @ref, @tier, @pii, @language, 'Pending', @now, @expires,
                     @role, @client, @chart, @mask, @today, @wait
                WHERE (SELECT COUNT(*) FROM app.[file] WHERE tenant_id = @tenant AND user_id = @user AND created_at > DATEADD(hour, -1, @now)) < @max;
                """);
            AddAnsi(command, "@id", 30, file.Id);
            AddText(command, "@run", 64, run.RunId.Value);
            AddAnsi(command, "@handle", 30, file.ResultHandle);
            AddAnsi(command, "@format", 8, file.Format);
            AddAnsi(command, "@name", 100, file.Name);
            AddAnsi(command, "@mime", 100, file.Mime);
            AddAnsi(command, "@ref", 200, file.Reference);
            AddInt(command, "@tier", file.Tier);
            AddBit(command, "@pii", file.ContainsPii);
            AddAnsi(command, "@language", 8, file.Language);
            AddInt(command, "@max", maxPerHour);
            AddTime(command, "@now", file.CreatedAt);
            AddTime(command, "@expires", file.ExpiresAt);
            AddText(command, "@role", 16, run.Caller.Role);
            AddText(command, "@client", 32, run.Caller.Client.Length <= 32 ? run.Caller.Client : run.Caller.Client[..32]);
            AddBit(command, "@chart", job.IncludeChart);
            AddBit(command, "@mask", job.MaskPii);
            command.Parameters.Add("@today", SqlDbType.Date).Value = job.Today.ToDateTime(TimeOnly.MinValue);
            AddTime(command, "@wait", job.WaitUntil);
            return await command.ExecuteNonQueryAsync(ct) > 0;
        },
        ct);

    public Task SetJobIdAsync(Guid tenantId, string id, string jobId, CancellationToken ct) => ExecuteAsync(
        tenantId, "UPDATE app.[file] SET job_id = @job WHERE file_id = @id;", command =>
        {
            AddAnsi(command, "@id", 30, id);
            AddText(command, "@job", 64, jobId);
        }, ct);

    /// <summary>Other background files of the tenant that are queued or rendered now.</summary>
    public Task<int> CountActiveAsync(Guid tenantId, string exceptId, DateTimeOffset staleBefore, CancellationToken ct) => database.UseAsync(
        tenantId,
        async connection =>
        {
            await using var command = new SqlCommand(
                """
                SELECT COUNT(*) FROM app.[file]
                WHERE tenant_id = @tenant AND job_role IS NOT NULL AND file_id <> @id
                  AND (status = 'Pending' OR (status = 'Rendering' AND job_heartbeat_at > @stale));
                """, connection);
            command.Parameters.Add("@tenant", SqlDbType.UniqueIdentifier).Value = tenantId;
            AddAnsi(command, "@id", 30, exceptId);
            AddTime(command, "@stale", staleBefore);
            return (int)(await command.ExecuteScalarAsync(ct))!;
        },
        ct);

    /// <summary>The row of a background file; null when there is none.</summary>
    public Task<JobRow?> GetAsync(Guid tenantId, string id, CancellationToken ct) => database.UseAsync(
        tenantId,
        async connection =>
        {
            await using var command = new SqlCommand(
                """
                SELECT f.status, f.user_id, f.run_id, r.thread_id, r.started_at, f.result_handle, f.format, f.name, f.mime, f.storage_ref, f.tier,
                       f.contains_pii, f.language, f.created_at, f.expires_at, f.job_role, f.job_client, f.job_include_chart, f.job_mask_pii,
                       f.job_today, f.job_attempts, f.job_wait_until, f.job_handover, f.job_cancel_requested_at, f.error_code,
                       f.size_bytes, f.row_count, f.truncated
                FROM app.[file] AS f JOIN app.run AS r ON r.run_id = f.run_id
                WHERE f.file_id = @id AND f.tenant_id = @tenant AND f.job_role IS NOT NULL;
                """, connection);
            command.Parameters.Add("@tenant", SqlDbType.UniqueIdentifier).Value = tenantId;
            AddAnsi(command, "@id", 30, id);
            await using var reader = await command.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct))
            {
                return null;
            }

            return new JobRow(
                id,
                tenantId,
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                Utc(reader, 4)!.Value,
                reader.IsDBNull(5) ? null : reader.GetString(5),
                reader.GetString(6),
                reader.GetString(7),
                reader.GetString(8),
                reader.GetString(9),
                reader.IsDBNull(10) ? 1 : reader.GetByte(10),
                reader.GetBoolean(11),
                reader.GetString(12),
                Utc(reader, 13)!.Value,
                Utc(reader, 14)!.Value,
                reader.GetString(15),
                reader.IsDBNull(16) ? "" : reader.GetString(16),
                !reader.IsDBNull(17) && reader.GetBoolean(17),
                !reader.IsDBNull(18) && reader.GetBoolean(18),
                reader.IsDBNull(19) ? DateOnly.FromDateTime(Utc(reader, 13)!.Value.UtcDateTime) : DateOnly.FromDateTime(reader.GetDateTime(19)),
                reader.GetByte(20),
                Utc(reader, 21),
                reader.IsDBNull(22) ? null : reader.GetString(22),
                !reader.IsDBNull(23),
                reader.IsDBNull(24) ? null : reader.GetString(24),
                reader.IsDBNull(25) ? 0 : reader.GetInt64(25),
                reader.IsDBNull(26) ? null : reader.GetInt32(26),
                !reader.IsDBNull(27) && reader.GetBoolean(27));
        },
        ct);

    /// <summary>
    /// Takes a place of the tenant for the render, at most <paramref name="maxPerTenant"/> at once on all instances
    /// (BR-EXP-E09-16): an application lock per tenant orders the jobs that ask at the same time.
    /// </summary>
    /// <returns>False when the tenant has no free place, or the file is no longer waiting.</returns>
    public Task<bool> TryStartAsync(Guid tenantId, string id, int maxPerTenant, DateTimeOffset now, DateTimeOffset staleBefore, CancellationToken ct) => database.UseAsync(
        tenantId,
        async connection =>
        {
            await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(ct);
            await using (var command = new SqlCommand(
                """
                DECLARE @resource nvarchar(255) = N'colorfly.export-slots.' + CONVERT(nvarchar(36), @tenant);
                DECLARE @locked int;
                EXEC @locked = sp_getapplock @Resource = @resource, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 10000;
                IF @locked < 0
                    THROW 50290, N'The export places of the tenant are locked.', 1;

                UPDATE app.[file]
                SET status = 'Rendering', job_attempts = job_attempts + 1, job_heartbeat_at = @now
                WHERE file_id = @id AND tenant_id = @tenant AND status = 'Pending' AND job_cancel_requested_at IS NULL
                  AND (SELECT COUNT(*) FROM app.[file]
                       WHERE tenant_id = @tenant AND job_role IS NOT NULL AND status = 'Rendering' AND job_heartbeat_at > @stale) < @max;
                SELECT @@ROWCOUNT;
                """, connection, transaction))
            {
                command.Parameters.Add("@tenant", SqlDbType.UniqueIdentifier).Value = tenantId;
                AddAnsi(command, "@id", 30, id);
                AddInt(command, "@max", maxPerTenant);
                AddTime(command, "@now", now);
                AddTime(command, "@stale", staleBefore);
                var started = (int)(await command.ExecuteScalarAsync(ct))! > 0;
                await transaction.CommitAsync(ct);
                return started;
            }
        },
        ct);

    /// <summary>Notes that the render runs.</summary>
    /// <returns>True when a cancel has been asked for.</returns>
    public Task<bool> BeatAsync(Guid tenantId, string id, DateTimeOffset now, CancellationToken ct) => database.UseAsync(
        tenantId,
        async connection =>
        {
            await using var command = new SqlCommand(
                """
                UPDATE app.[file] SET job_heartbeat_at = @now OUTPUT inserted.job_cancel_requested_at
                WHERE file_id = @id AND tenant_id = @tenant AND status = 'Rendering';
                """, connection);
            command.Parameters.Add("@tenant", SqlDbType.UniqueIdentifier).Value = tenantId;
            AddAnsi(command, "@id", 30, id);
            AddTime(command, "@now", now);
            var cancelled = await command.ExecuteScalarAsync(ct);
            return cancelled is DateTime;
        },
        ct);

    /// <summary>Back into the queue for the retry; the place of the tenant is free again.</summary>
    public Task BackToQueueAsync(Guid tenantId, string id, CancellationToken ct) => ExecuteAsync(
        tenantId, "UPDATE app.[file] SET status = 'Pending', job_heartbeat_at = NULL WHERE file_id = @id AND status = 'Rendering';",
        command => AddAnsi(command, "@id", 30, id), ct);

    /// <summary>A render whose instance has stopped beating (it died): the file waits in the queue again.</summary>
    /// <returns>False while the render still runs.</returns>
    public async Task<bool> TryReclaimStaleAsync(Guid tenantId, string id, DateTimeOffset staleBefore, CancellationToken ct) => await ExecuteAsync(
        tenantId, "UPDATE app.[file] SET status = 'Pending', job_heartbeat_at = NULL WHERE file_id = @id AND status = 'Rendering' AND (job_heartbeat_at IS NULL OR job_heartbeat_at < @stale);",
        command =>
        {
            AddAnsi(command, "@id", 30, id);
            AddTime(command, "@stale", staleBefore);
        }, ct) > 0;

    /// <summary>A queued or running background file that will never be ready.</summary>
    public Task FailAsync(Guid tenantId, string id, string errorCode, CancellationToken ct) => ExecuteAsync(
        tenantId, "UPDATE app.[file] SET status = 'Failed', error_code = @error, job_heartbeat_at = NULL WHERE file_id = @id AND status IN ('Pending', 'Rendering');",
        command =>
        {
            AddAnsi(command, "@id", 30, id);
            AddAnsi(command, "@error", 40, errorCode);
        }, ct);

    /// <summary>
    /// Who tells the user: the run that waits (<c>run</c>), or the job with a part of the thread (<c>thread</c>), which it may
    /// only while no run waits: the run has let go, its wait has passed, or it has ended. Exactly one of them gets it.
    /// </summary>
    public Task<bool> TryClaimAsync(Guid tenantId, string id, string who, DateTimeOffset now, CancellationToken ct) => database.UseAsync(
        tenantId,
        async connection =>
        {
            await using var command = new SqlCommand(
                """
                UPDATE app.[file] SET job_handover = @who
                WHERE file_id = @id AND tenant_id = @tenant AND job_handover IS NULL AND status NOT IN ('Pending', 'Rendering')
                  AND (@who = 'run' OR job_wait_until IS NULL OR job_wait_until <= @now
                       OR NOT EXISTS (SELECT 1 FROM app.run AS r WHERE r.run_id = app.[file].run_id AND r.status = 'Running'));
                """, connection);
            command.Parameters.Add("@tenant", SqlDbType.UniqueIdentifier).Value = tenantId;
            AddAnsi(command, "@id", 30, id);
            AddAnsi(command, "@who", 8, who);
            AddTime(command, "@now", now);
            return await command.ExecuteNonQueryAsync(ct) > 0;
        },
        ct);

    /// <summary>Gives a claim back, when the thread could not take the part yet.</summary>
    public Task UnclaimAsync(Guid tenantId, string id, CancellationToken ct) => ExecuteAsync(
        tenantId, "UPDATE app.[file] SET job_handover = NULL WHERE file_id = @id AND job_handover = 'thread';",
        command => AddAnsi(command, "@id", 30, id), ct);

    /// <summary>No run waits for the file any more.</summary>
    public Task StopWaitingAsync(Guid tenantId, string id, CancellationToken ct) => ExecuteAsync(
        tenantId, "UPDATE app.[file] SET job_wait_until = NULL WHERE file_id = @id;",
        command => AddAnsi(command, "@id", 30, id), ct);

    /// <summary>An explicit cancel of the run (UC-EXP-02 5b). Gives the files that were still queued or rendered.</summary>
    public Task<List<string>> RequestCancelAsync(TenantUserContext caller, RunId runId, DateTimeOffset now, CancellationToken ct) => database.UseAsync(
        caller,
        async connection =>
        {
            await using var command = Command(connection, null, caller,
                """
                UPDATE app.[file] SET job_cancel_requested_at = ISNULL(job_cancel_requested_at, @now)
                OUTPUT inserted.file_id
                WHERE run_id = @run AND tenant_id = @tenant AND user_id = @user AND job_role IS NOT NULL AND status IN ('Pending', 'Rendering');
                """);
            AddText(command, "@run", 64, runId.Value);
            AddTime(command, "@now", now);
            var ids = new List<string>();
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                ids.Add(reader.GetString(0));
            }

            return ids;
        },
        ct);

    /// <summary>
    /// Puts parts behind the answer of the run that asked for the file (UC-EXP-02 5a): the app shows them on replay.
    /// </summary>
    /// <returns>False while the run has not stored its answer yet.</returns>
    public Task<bool> AppendAsync(Guid tenantId, string runId, IReadOnlyList<MessagePart> parts, CancellationToken ct) => database.UseAsync(
        tenantId,
        async connection =>
        {
            await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(ct);
            string? messageId;
            int last;
            await using (var command = new SqlCommand(
                """
                SELECT TOP (1) m.message_id,
                    ISNULL((SELECT MAX(p.part_no) FROM app.message_part AS p WITH (UPDLOCK, HOLDLOCK) WHERE p.message_id = m.message_id), 0)
                FROM app.message AS m
                WHERE m.run_id = @run AND m.tenant_id = @tenant AND m.role = 'assistant'
                ORDER BY m.seq DESC;
                """, connection, transaction))
            {
                command.Parameters.Add("@tenant", SqlDbType.UniqueIdentifier).Value = tenantId;
                AddText(command, "@run", 64, runId);
                await using var reader = await command.ExecuteReaderAsync(ct);
                if (!await reader.ReadAsync(ct))
                {
                    return false;
                }

                (messageId, last) = (reader.GetString(0), Convert.ToInt32(reader.GetValue(1), System.Globalization.CultureInfo.InvariantCulture));
            }

            for (var i = 0; i < parts.Count; i++)
            {
                await using var command = new SqlCommand(
                    """
                    INSERT INTO app.message_part (message_id, tenant_id, part_no, part_type, name, llm_text, display_text, content_json)
                    VALUES (@message, @tenant, @no, @type, @name, @text, @text, @json);
                    """, connection, transaction);
                command.Parameters.Add("@tenant", SqlDbType.UniqueIdentifier).Value = tenantId;
                AddAnsi(command, "@message", 30, messageId);
                command.Parameters.Add("@no", SqlDbType.SmallInt).Value = last + i + 1;
                AddAnsi(command, "@type", 12, parts[i].Name is null ? "text" : "custom");
                AddText(command, "@name", 64, parts[i].Name);
                AddText(command, "@text", -1, parts[i].Text);
                AddText(command, "@json", -1, parts[i].Json);
                await command.ExecuteNonQueryAsync(ct);
            }

            await transaction.CommitAsync(ct);
            return true;
        },
        ct);

    private Task<int> ExecuteAsync(Guid tenantId, string sql, Action<SqlCommand> parameters, CancellationToken ct) => database.UseAsync(
        tenantId,
        async connection =>
        {
#pragma warning disable CA2100 // every caller passes a constant text
            await using var command = new SqlCommand(sql, connection);
#pragma warning restore CA2100
            parameters(command);
            return await command.ExecuteNonQueryAsync(ct);
        },
        ct);

    private static DateTimeOffset? Utc(SqlDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : new DateTimeOffset(DateTime.SpecifyKind(reader.GetDateTime(ordinal), DateTimeKind.Utc));
}

/// <summary>What the job needs besides the row of the file.</summary>
/// <param name="IncludeChart">For docx and pdf.</param>
/// <param name="MaskPii">Masked whatever the role may see.</param>
/// <param name="Today">The day of the request.</param>
/// <param name="WaitUntil">Until then the run that asked waits for the file.</param>
internal sealed record PendingJob(bool IncludeChart, bool MaskPii, DateOnly Today, DateTimeOffset WaitUntil);

/// <summary>A background file as the job and the waiting run read it.</summary>
internal sealed record JobRow(
    string Id,
    Guid TenantId,
    string Status,
    string UserId,
    string RunId,
    string ThreadId,
    DateTimeOffset RunStartedAt,
    string? ResultHandle,
    string Format,
    string Name,
    string Mime,
    string Reference,
    int Tier,
    bool ContainsPii,
    string Language,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt,
    string Role,
    string Client,
    bool IncludeChart,
    bool MaskPii,
    DateOnly Today,
    int Attempts,
    DateTimeOffset? WaitUntil,
    string? Handover,
    bool CancelRequested,
    string? ErrorCode,
    long Size,
    int? Rows,
    bool Truncated)
{
    /// <summary>Ready, Failed, or taken out of use by a purge, a thread deletion or an erasure.</summary>
    public bool IsFinal => Status is not ("Pending" or "Rendering");
}
