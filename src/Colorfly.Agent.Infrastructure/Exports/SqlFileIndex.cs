using System.Data;
using Colorfly.Agent.Core.Conversations;
using Colorfly.Agent.Core.Exports;
using Colorfly.Agent.Core.Jobs;
using Colorfly.Agent.Core.Runs;
using Colorfly.Agent.Infrastructure.Conversations;
using Colorfly.Agent.Infrastructure.Runs;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using static Colorfly.Agent.Infrastructure.Runs.AgentDatabase;

namespace Colorfly.Agent.Infrastructure.Exports;

/// <summary>The rows of <c>app.file</c>.</summary>
internal sealed partial class SqlFileIndex(AgentDatabase database, IForeignReferenceLog references, IFileStore store, TimeProvider time, ILogger<SqlFileIndex> logger) : IFileDownloads
{
    private const string MissingBytes = "STORAGE_MISSING";

    /// <summary>Notes a file that is being made.</summary>
    /// <returns>False when the user has made too many within the last hour.</returns>
    public Task<bool> TryAddAsync(RunContext run, NewFile file, int maxPerHour, CancellationToken ct) => database.UseAsync(
        run.Caller,
        async connection =>
        {
            await using var command = Command(connection, null, run.Caller,
                """
                INSERT INTO app.[file]
                    (file_id, tenant_id, user_id, run_id, result_handle, format, name, mime, storage_ref, tier, contains_pii, language, status, created_at, expires_at)
                SELECT @id, @tenant, @user, @run, @handle, @format, @name, @mime, @ref, @tier, @pii, @language, 'Rendering', @now, @expires
                WHERE (SELECT COUNT(*) FROM app.[file] WHERE tenant_id = @tenant AND user_id = @user AND created_at > DATEADD(hour, -1, @now) AND format <> 'png') < @max;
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
            return await command.ExecuteNonQueryAsync(ct) > 0;
        },
        ct);

    /// <summary>Notes the picture of a chart (E08 <c>pngUrl</c>). It is no export: the hourly limit of files neither applies nor counts it.</summary>
    public Task AddPictureAsync(RunContext run, NewFile file, CancellationToken ct) => TryAddAsync(run, file, int.MaxValue, ct);

    /// <param name="tenantId">The tenant of the file.</param>
    /// <param name="id">The file.</param>
    /// <param name="resultHandle">The result it was made from; another one than at first after a second query.</param>
    /// <param name="bytes">What was written.</param>
    /// <param name="rows">Data rows.</param>
    /// <param name="truncated">True when the query had more rows.</param>
    /// <param name="containsPii">Personal data unmasked in the file.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>False when the row is no longer Rendering: a thread deletion or an erasure has taken it out of use.</returns>
    public Task<bool> SetReadyAsync(Guid tenantId, string id, string resultHandle, StoredBytes bytes, int rows, bool truncated, bool containsPii, CancellationToken ct) => database.UseAsync(
        tenantId,
        async connection =>
        {
            await using var command = new SqlCommand(
                """
                UPDATE app.[file]
                SET status = 'Ready', result_handle = @handle, size_bytes = @size, sha256 = @hash, row_count = @rows, truncated = @truncated,
                    contains_pii = @pii, job_heartbeat_at = NULL
                WHERE file_id = @id AND status = 'Rendering';
                """, connection);
            AddBit(command, "@pii", containsPii);
            AddAnsi(command, "@id", 30, id);
            AddAnsi(command, "@handle", 30, resultHandle);
            command.Parameters.Add("@size", SqlDbType.BigInt).Value = bytes.Size;
            command.Parameters.Add("@hash", SqlDbType.Binary, 32).Value = bytes.Sha256;
            AddInt(command, "@rows", rows);
            AddBit(command, "@truncated", truncated);
            return await command.ExecuteNonQueryAsync(ct) > 0;
        },
        ct);

    public Task SetFailedAsync(Guid tenantId, string id, string errorCode, CancellationToken ct) => database.UseAsync(
        tenantId,
        async connection =>
        {
            await using var command = new SqlCommand(
                "UPDATE app.[file] SET status = 'Failed', error_code = @error WHERE file_id = @id AND status IN ('Rendering', 'Ready');", connection);
            AddAnsi(command, "@id", 30, id);
            AddAnsi(command, "@error", 40, errorCode);
            return await command.ExecuteNonQueryAsync(ct);
        },
        ct);

    public async Task<FileDownload> OpenAsync(TenantUserContext caller, string fileId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(caller);
        if (!FileIds.IsValid(fileId))
        {
            throw new NotFoundException(RefTypes.File);
        }

        var (name, mime, size, runId, reference) = await database.UseAsync(
            caller,
            async connection =>
            {
                await using (var command = Command(connection, null, caller,
                    """
                    SELECT name, mime, size_bytes, run_id, storage_ref
                    FROM app.[file]
                    WHERE file_id = @id AND tenant_id = @tenant AND user_id = @user AND status = 'Ready' AND expires_at > @now;
                    """))
                {
                    AddAnsi(command, "@id", 30, fileId);
                    AddTime(command, "@now", time.GetUtcNow());
                    await using var reader = await command.ExecuteReaderAsync(ct);
                    if (await reader.ReadAsync(ct))
                    {
                        return (reader.GetString(0), reader.GetString(1), reader.GetInt64(2), reader.GetString(3), reader.GetString(4));
                    }
                }

                throw await OwnedRows.NotFoundAsync(connection, caller, references, RefTypes.File, fileId, ct);
            },
            ct);
        if (store.Open(reference) is not { } content)
        {
            await SetFailedAsync(caller.TenantId, fileId, MissingBytes, ct);
            LogMissing(fileId); // the volume has lost a file: for the operators (E09 §8)
            throw new NotFoundException(RefTypes.File);
        }

        try
        {
            await CountDownloadAsync(caller.TenantId, fileId, ct);
            return new(name, mime, size, runId, content);
        }
        catch
        {
            await content.DisposeAsync();
            throw;
        }
    }

    /// <summary>Takes expired files and old failures out of use, at most 500 at a time (UC-EXP-05).</summary>
    /// <param name="job">The purge, on whose audited system connection every tenant is read.</param>
    /// <param name="ct">Cancels the call.</param>
    public Task<List<ExpiredFile>> TakeExpiredAsync(SystemJob job, CancellationToken ct) => database.UseForJobAsync(
        job,
        async connection =>
        {
            await using var command = new SqlCommand(
                """
                UPDATE TOP (500) app.[file]
                SET status = 'Expired'
                OUTPUT inserted.file_id, inserted.tenant_id, inserted.storage_ref, ISNULL(inserted.size_bytes, 0)
                WHERE (status IN ('Ready', 'Expired') AND expires_at <= @now)
                   OR (status IN ('Pending', 'Rendering', 'Failed') AND created_at <= DATEADD(day, -1, @now));
                """, connection);
            AddTime(command, "@now", time.GetUtcNow());
            var files = new List<ExpiredFile>();
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                files.Add(new(reader.GetString(0), reader.GetGuid(1), reader.GetString(2), reader.GetInt64(3)));
            }

            return files;
        },
        ct);

    public Task SetDeletedAsync(Guid tenantId, string id, CancellationToken ct) => database.UseAsync(
        tenantId,
        async connection =>
        {
            await using var command = new SqlCommand(
                "UPDATE app.[file] SET status = 'Deleted', deleted_at = @now WHERE file_id = @id AND status = 'Expired';", connection);
            AddAnsi(command, "@id", 30, id);
            AddTime(command, "@now", time.GetUtcNow());
            return await command.ExecuteNonQueryAsync(ct);
        },
        ct);

    /// <summary>A Ready file whose bytes were deleted before anybody got it, such as the file of a stopped schedule run.</summary>
    public Task DiscardAsync(Guid tenantId, string id, CancellationToken ct) => database.UseAsync(
        tenantId,
        async connection =>
        {
            await using var command = new SqlCommand(
                "UPDATE app.[file] SET status = 'Deleted', deleted_at = @now WHERE file_id = @id AND status = 'Ready';", connection);
            AddAnsi(command, "@id", 30, id);
            AddTime(command, "@now", time.GetUtcNow());
            return await command.ExecuteNonQueryAsync(ct);
        },
        ct);

    [LoggerMessage(EventId = 9013, EventName = "files.storage_missing", Level = LogLevel.Error, Message = "File {fileId} is ready but its bytes are gone")]
    private partial void LogMissing(string fileId);

    private Task<int> CountDownloadAsync(Guid tenantId, string id, CancellationToken ct) => database.UseAsync(
        tenantId,
        async connection =>
        {
            await using var command = new SqlCommand("UPDATE app.[file] SET download_count += 1 WHERE file_id = @id;", connection);
            AddAnsi(command, "@id", 30, id);
            return await command.ExecuteNonQueryAsync(ct);
        },
        ct);
}

internal sealed record NewFile(
    string Id,
    string ResultHandle,
    string Format,
    string Name,
    string Mime,
    string Reference,
    int Tier,
    string Language,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt)
{
    /// <summary>True when the file shows personal data unmasked (E09 <c>contains_pii</c>): no signed link, no large email (DR-0132).</summary>
    public bool ContainsPii { get; init; }
}

internal sealed record ExpiredFile(string Id, Guid TenantId, string Reference, long Size);
