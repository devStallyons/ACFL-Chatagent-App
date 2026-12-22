using System.Data;
using System.Text.Json;
using Colorfly.Agent.Core.Admin;
using Colorfly.Agent.Core.Catalogues;
using Colorfly.Agent.Infrastructure.Runs;
using Microsoft.Data.SqlClient;
using static Colorfly.Agent.Infrastructure.Runs.AgentDatabase;

namespace Colorfly.Agent.Infrastructure.Catalogues;

/// <summary>An example as a publish writes it: content of the bundle, and the views that the guard found.</summary>
internal sealed record ExampleWrite(string? Key, string Question, string Language, string Sql, IReadOnlyList<string> Tags, IReadOnlyList<string> Views, string Source)
{
    public string? SourceRunId { get; init; }

    public Guid? PromotionId { get; init; }
}

/// <summary>Reads and writes <c>app.approved_example</c> (E06 §6) and marks promotions Applied (E14 §8.3).</summary>
internal sealed class ExampleRepository(AgentDatabase database)
{
    private const string Columns =
        "example_id, example_key, question, language, sql_text, tags_json, objects_json, store_version, status, source, approved_by, approved_at, "
        + "source_run_id, promotion_id, retired_reason";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <exception cref="Core.Runs.RunStoreException">The database cannot be used.</exception>
    public Task<List<ApprovedExample>> ReadActiveAsync(CancellationToken ct) => database.UseWithoutTenantAsync(
        async connection =>
        {
            await using var command = new SqlCommand($"SELECT {Columns} FROM app.approved_example WHERE status = 'active';", connection);
            return await ReadAllAsync(command, ct);
        },
        ct);

    public Task<ApprovedExample?> ReadAsync(Guid id, CancellationToken ct) => database.UseWithoutTenantAsync(
        async connection =>
        {
            await using var command = new SqlCommand($"SELECT {Columns} FROM app.approved_example WHERE example_id = @id;", connection);
            command.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = id;
            return (await ReadAllAsync(command, ct)).FirstOrDefault();
        },
        ct);

    public Task<AdminPage<ApprovedExample>> ListAsync(string? status, int page, int pageSize, CancellationToken ct) => database.UseWithoutTenantAsync(
        async connection =>
        {
            await using var command = new SqlCommand(
                $"""
                SELECT {Columns} FROM app.approved_example WHERE @status IS NULL OR status = @status
                ORDER BY store_version DESC, approved_at DESC, example_id OFFSET @skip ROWS FETCH NEXT @take ROWS ONLY;
                SELECT COUNT(*) FROM app.approved_example WHERE @status IS NULL OR status = @status;
                """,
                connection);
            AddAnsi(command, "@status", 10, status);
            AddInt(command, "@skip", (page - 1) * pageSize);
            AddInt(command, "@take", pageSize);
            var items = new List<ApprovedExample>();
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                items.Add(Read(reader));
            }

            await reader.NextResultAsync(ct);
            await reader.ReadAsync(ct);
            return new AdminPage<ApprovedExample>(items, page, pageSize, reader.GetInt32(0));
        },
        ct);

    /// <summary>Stores one example as active with the next store version.</summary>
    public Task<ApprovedExample> InsertAsync(ExampleWrite example, string by, DateTimeOffset at, CancellationToken ct) => database.UseWithoutTenantAsync(
        async connection =>
        {
            await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            var version = await NextVersionAsync(transaction, ct);
            var id = await InsertAsync(transaction, example, version, by, at, ct);
            await transaction.CommitAsync(CancellationToken.None);
            return (await ReadAsync(connection, id, ct))!;
        },
        ct);

    /// <summary>Sets the status; a change takes the next store version.</summary>
    /// <returns>Null when there is no such example.</returns>
    public Task<ApprovedExample?> SetStatusAsync(Guid id, string status, string? reason, DateTimeOffset at, CancellationToken ct) => database.UseWithoutTenantAsync(
        async connection =>
        {
            await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            var version = await NextVersionAsync(transaction, ct);
            await using (var command = new SqlCommand(
                """
                UPDATE app.approved_example
                SET status = @status, store_version = @version,
                    retired_reason = IIF(@status = 'retired', @reason, NULL), retired_at = IIF(@status = 'retired', @at, NULL)
                WHERE example_id = @id AND status <> @status;
                """,
                connection,
                transaction))
            {
                command.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = id;
                AddAnsi(command, "@status", 10, status);
                AddInt(command, "@version", version);
                AddText(command, "@reason", 400, Cut(reason, 400));
                AddTime(command, "@at", at);
                await command.ExecuteNonQueryAsync(ct);
            }

            await transaction.CommitAsync(CancellationToken.None);
            return await ReadAsync(connection, id, ct);
        },
        ct);

    /// <summary>
    /// What a publish does in one transaction: stores new and changed examples of the bundle, retires the examples that
    /// failed the checks and marks the promotions of the bundle Applied with the catalogue version.
    /// </summary>
    /// <returns>The store version after it, the keys added or changed, and the promotions that became Applied.</returns>
    public Task<(int StoreVersion, IReadOnlyList<string> Added, IReadOnlyList<Guid> Applied)> SyncAsync(
        IReadOnlyList<ExampleWrite> examples, IReadOnlyList<(Guid Id, string Reason)> retire, IReadOnlyList<Guid> promotions, string catalogueVersion,
        string by, DateTimeOffset at, CancellationToken ct) => database.UseWithoutTenantAsync(
        async connection =>
        {
            await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            var version = await NextVersionAsync(transaction, ct);
            var changed = false;
            var added = new List<string>();
            foreach (var example in examples)
            {
                await using var update = new SqlCommand(
                    """
                    DECLARE @found uniqueidentifier, @same bit;
                    SELECT @found = example_id,
                           @same = IIF(question = @question AND language = @language AND sql_text = @sql AND tags_json = @tags, 1, 0)
                    FROM app.approved_example WITH (UPDLOCK) WHERE example_key = @key;
                    IF @found IS NULL
                        SELECT 0;
                    ELSE IF @same = 1
                        SELECT 1;
                    ELSE
                    BEGIN
                        UPDATE app.approved_example
                        SET question = @question, language = @language, sql_text = @sql, tags_json = @tags, objects_json = @objects,
                            store_version = @version, status = 'active', source = @source, approved_by = @by, approved_at = @at,
                            promotion_id = @promotion, retired_reason = NULL, retired_at = NULL
                        WHERE example_id = @found;
                        SELECT 2;
                    END
                    """,
                    connection,
                    transaction);
                Add(update, example, version, by, at);
                switch ((int)(await update.ExecuteScalarAsync(ct))!)
                {
                    case 0:
                        await InsertAsync(transaction, example, version, by, at, ct);
                        break;
                    case 1:
                        continue; // the same content: nothing changes
                }

                changed = true;
                added.Add(example.Key!);
            }

            foreach (var (id, reason) in retire)
            {
                await using var command = new SqlCommand(
                    """
                    UPDATE app.approved_example SET status = 'retired', store_version = @version, retired_reason = @reason, retired_at = @at
                    WHERE example_id = @id AND status = 'active';
                    """,
                    connection,
                    transaction);
                command.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = id;
                AddInt(command, "@version", version);
                AddText(command, "@reason", 400, Cut(reason, 400));
                AddTime(command, "@at", at);
                changed |= await command.ExecuteNonQueryAsync(ct) > 0;
            }

            var applied = new List<Guid>();
            if (promotions.Count > 0)
            {
                await using var command = new SqlCommand(
                    """
                    UPDATE app.promotion SET status = 'Applied', applied_version = @catalogue, applied_at = @at
                    OUTPUT inserted.promotion_id
                    WHERE status <> 'Applied' AND target = 'example' AND promotion_id IN (SELECT CAST([value] AS uniqueidentifier) FROM OPENJSON(@ids));
                    """,
                    connection,
                    transaction);
                AddAnsi(command, "@catalogue", 64, catalogueVersion);
                AddTime(command, "@at", at);
                AddText(command, "@ids", -1, JsonSerializer.Serialize(promotions));
                await using var reader = await command.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    applied.Add(reader.GetGuid(0));
                }
            }

            await transaction.CommitAsync(CancellationToken.None);
            return (changed ? version : version - 1, (IReadOnlyList<string>)added, (IReadOnlyList<Guid>)applied);
        },
        ct);

    /// <summary>The highest store version; 0 for an empty store.</summary>
    public Task<int> VersionAsync(CancellationToken ct) => database.UseWithoutTenantAsync(
        async connection =>
        {
            await using var command = new SqlCommand("SELECT ISNULL(MAX(store_version), 0) FROM app.approved_example;", connection);
            return (int)(await command.ExecuteScalarAsync(ct))!;
        },
        ct);

    /// <summary>The next store version; the application lock keeps two writers from taking the same one.</summary>
    private static async Task<int> NextVersionAsync(SqlTransaction transaction, CancellationToken ct)
    {
        await using (var lockCommand = new SqlCommand("sp_getapplock", transaction.Connection, transaction) { CommandType = CommandType.StoredProcedure })
        {
            lockCommand.Parameters.Add("@Resource", SqlDbType.NVarChar, 255).Value = "approved_example";
            lockCommand.Parameters.Add("@LockMode", SqlDbType.VarChar, 32).Value = "Exclusive";
            lockCommand.Parameters.Add("@LockTimeout", SqlDbType.Int).Value = 4_000;
            var result = lockCommand.Parameters.Add("@Result", SqlDbType.Int);
            result.Direction = ParameterDirection.ReturnValue;
            await lockCommand.ExecuteNonQueryAsync(ct);
            if ((int)result.Value < 0)
            {
                throw new Core.Runs.RunStoreException("Another change of the example store is being written.");
            }
        }

        await using var command = new SqlCommand("SELECT ISNULL(MAX(store_version), 0) + 1 FROM app.approved_example;", transaction.Connection, transaction);
        return (int)(await command.ExecuteScalarAsync(ct))!;
    }

    private static async Task<Guid> InsertAsync(SqlTransaction transaction, ExampleWrite example, int version, string by, DateTimeOffset at, CancellationToken ct)
    {
        var id = Guid.CreateVersion7();
        await using var command = new SqlCommand(
            """
            INSERT INTO app.approved_example
                (example_id, example_key, question, language, sql_text, tags_json, objects_json, store_version, status, source, approved_by, approved_at,
                 source_run_id, promotion_id)
            VALUES (@id, @key, @question, @language, @sql, @tags, @objects, @version, 'active', @source, @by, @at, @run, @promotion);
            """,
            transaction.Connection,
            transaction);
        command.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = id;
        Add(command, example, version, by, at);
        AddText(command, "@run", 64, example.SourceRunId);
        await command.ExecuteNonQueryAsync(ct);
        return id;
    }

    private static void Add(SqlCommand command, ExampleWrite example, int version, string by, DateTimeOffset at)
    {
        AddAnsi(command, "@key", 64, example.Key);
        AddText(command, "@question", 500, example.Question);
        AddAnsi(command, "@language", 8, example.Language);
        AddText(command, "@sql", -1, example.Sql);
        AddText(command, "@tags", 1000, JsonSerializer.Serialize(example.Tags));
        AddText(command, "@objects", 1000, JsonSerializer.Serialize(example.Views));
        AddInt(command, "@version", version);
        AddAnsi(command, "@source", 10, example.Source);
        AddText(command, "@by", 100, Cut(by, 100));
        AddTime(command, "@at", at);
        command.Parameters.Add("@promotion", SqlDbType.UniqueIdentifier).Value = (object?)example.PromotionId ?? DBNull.Value;
    }

    private static async Task<ApprovedExample?> ReadAsync(SqlConnection connection, Guid id, CancellationToken ct)
    {
        await using var command = new SqlCommand($"SELECT {Columns} FROM app.approved_example WHERE example_id = @id;", connection);
        command.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = id;
        return (await ReadAllAsync(command, ct)).FirstOrDefault();
    }

    private static async Task<List<ApprovedExample>> ReadAllAsync(SqlCommand command, CancellationToken ct)
    {
        var items = new List<ApprovedExample>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            items.Add(Read(reader));
        }

        return items;
    }

    private static ApprovedExample Read(SqlDataReader reader) => new(
        reader.GetGuid(0),
        reader.IsDBNull(1) ? null : reader.GetString(1),
        reader.GetString(2),
        reader.GetString(3),
        reader.GetString(4),
        JsonSerializer.Deserialize<List<string>>(reader.GetString(5), Json) ?? [],
        JsonSerializer.Deserialize<List<string>>(reader.GetString(6), Json) ?? [],
        reader.GetInt32(7),
        reader.GetString(8),
        reader.GetString(9),
        reader.GetString(10),
        new DateTimeOffset(DateTime.SpecifyKind(reader.GetDateTime(11), DateTimeKind.Utc)))
    {
        SourceRunId = reader.IsDBNull(12) ? null : reader.GetString(12),
        PromotionId = reader.IsDBNull(13) ? null : reader.GetGuid(13),
        RetiredReason = reader.IsDBNull(14) ? null : reader.GetString(14),
    };

    private static string? Cut(string? text, int length) => text is null || text.Length <= length ? text : text[..length];
}
