using System.Data;
using System.Text.Json;
using Colorfly.Agent.Core.Catalogues;
using Colorfly.Agent.Core.Runs;
using Colorfly.Agent.Infrastructure.Runs;
using Microsoft.Data.SqlClient;

namespace Colorfly.Agent.Infrastructure.Catalogues;

/// <summary>The Active version as the poll reads it: no bundle, only what tells whether it changed.</summary>
internal sealed record ActiveVersionRef(string Version, string Sha256, DateTimeOffset PublishedAt);

/// <summary>Reads and writes <c>app.catalogue_version</c> and <c>app.catalogue_publication</c>.</summary>
internal sealed class CatalogueVersionStore(AgentDatabase database)
{
    public const string Validated = "Validated";
    public const string Active = "Active";
    public const string Retired = "Retired";

    private const string InfoColumns =
        "version, semver, git_sha, status, sha256, entries_json, validation_json, published_by, published_at, activated_at";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <exception cref="RunStoreException">The database cannot be used.</exception>
    public Task<ActiveVersionRef?> ReadActiveAsync(CancellationToken ct) => database.UseWithoutTenantAsync(
        async connection =>
        {
            await using var command = new SqlCommand("SELECT version, sha256, published_at FROM app.catalogue_version WHERE status = 'Active';", connection);
            await using var reader = await command.ExecuteReaderAsync(ct);
            return await reader.ReadAsync(ct)
                ? new ActiveVersionRef(reader.GetString(0), Convert.ToHexStringLower((byte[])reader[1]), Utc(reader, 2))
                : null;
        },
        ct);

    public Task<byte[]?> ReadBundleAsync(string version, CancellationToken ct) => database.UseWithoutTenantAsync(
        async connection =>
        {
            await using var command = new SqlCommand("SELECT bundle FROM app.catalogue_version WHERE version = @version;", connection);
            AgentDatabase.AddAnsi(command, "@version", 64, version);
            return await command.ExecuteScalarAsync(ct) as byte[];
        },
        ct);

    public Task<CatalogueVersionInfo?> ReadAsync(string version, CancellationToken ct) => database.UseWithoutTenantAsync(
        async connection =>
        {
            await using var command = new SqlCommand($"SELECT {InfoColumns} FROM app.catalogue_version WHERE version = @version;", connection);
            AgentDatabase.AddAnsi(command, "@version", 64, version);
            await using var reader = await command.ExecuteReaderAsync(ct);
            return await reader.ReadAsync(ct) ? InfoOf(reader) : null;
        },
        ct);

    public Task<CataloguePage<CatalogueVersionInfo>> ListAsync(int page, int pageSize, CancellationToken ct) => database.UseWithoutTenantAsync(
        async connection =>
        {
            await using var command = new SqlCommand(
                $"""
                SELECT {InfoColumns}, COUNT(*) OVER () FROM app.catalogue_version
                ORDER BY published_at DESC, version DESC OFFSET @skip ROWS FETCH NEXT @take ROWS ONLY;
                """,
                connection);
            AgentDatabase.AddInt(command, "@skip", (page - 1) * pageSize);
            AgentDatabase.AddInt(command, "@take", pageSize);
            var items = new List<CatalogueVersionInfo>();
            var total = 0;
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                items.Add(InfoOf(reader));
                total = reader.GetInt32(10);
            }

            return new CataloguePage<CatalogueVersionInfo>(items, page, pageSize, items.Count > 0 ? total : await CountAsync(connection, "app.catalogue_version", ct));
        },
        ct);

    public Task<CataloguePage<CataloguePublication>> ListPublicationsAsync(int page, int pageSize, CancellationToken ct) => database.UseWithoutTenantAsync(
        async connection =>
        {
            await using var command = new SqlCommand(
                """
                SELECT publication_id, version, bundle_sha256, outcome, errors_json, published_by, published_at, COUNT(*) OVER ()
                FROM app.catalogue_publication
                ORDER BY published_at DESC, publication_id OFFSET @skip ROWS FETCH NEXT @take ROWS ONLY;
                """,
                connection);
            AgentDatabase.AddInt(command, "@skip", (page - 1) * pageSize);
            AgentDatabase.AddInt(command, "@take", pageSize);
            var items = new List<CataloguePublication>();
            var total = 0;
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                items.Add(new(
                    reader.GetGuid(0),
                    await reader.IsDBNullAsync(1, ct) ? null : reader.GetString(1),
                    reader.GetString(2),
                    reader.GetString(3),
                    JsonSerializer.Deserialize<List<string>>(reader.GetString(4), Json) ?? [],
                    reader.GetString(5),
                    Utc(reader, 6)));
                total = reader.GetInt32(7);
            }

            return new CataloguePage<CataloguePublication>(items, page, pageSize, items.Count > 0 ? total : await CountAsync(connection, "app.catalogue_publication", ct));
        },
        ct);

    /// <summary>Records one publish attempt.</summary>
    public Task LogAsync(string? version, string sha256, string outcome, IReadOnlyList<string> errors, string by, DateTimeOffset at, CancellationToken ct) =>
        database.UseWithoutTenantAsync(
            async connection =>
            {
                await using var command = new SqlCommand(
                    """
                    INSERT INTO app.catalogue_publication (publication_id, version, bundle_sha256, outcome, errors_json, published_by, published_at)
                    VALUES (@id, @version, @sha, @outcome, @errors, @by, @at);
                    """,
                    connection);
                command.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = Guid.CreateVersion7();
                AgentDatabase.AddAnsi(command, "@version", 64, version);
                command.Parameters.Add("@sha", SqlDbType.Char, 64).Value = sha256;
                AgentDatabase.AddAnsi(command, "@outcome", 10, outcome);
                AgentDatabase.AddText(command, "@errors", -1, JsonSerializer.Serialize(errors.Take(200), Json));
                AgentDatabase.AddText(command, "@by", 100, Cut(by));
                AgentDatabase.AddTime(command, "@at", at);
                return await command.ExecuteNonQueryAsync(ct);
            },
            ct);

    /// <summary>
    /// Stores a new version as Validated and, when <paramref name="activate"/> is set, makes it the only Active one, all in one
    /// transaction.
    /// </summary>
    /// <returns>False when the version was stored before: then nothing changed.</returns>
    public Task<bool> InsertAsync(CatalogueVersionInfo info, byte[] bundle, bool activate, CancellationToken ct) => database.UseWithoutTenantAsync(
        async connection =>
        {
            await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            await LockAsync(transaction, ct);
            await using (var exists = new SqlCommand("SELECT COUNT(*) FROM app.catalogue_version WHERE version = @version;", connection, transaction))
            {
                AgentDatabase.AddAnsi(exists, "@version", 64, info.Version);
                if ((int)(await exists.ExecuteScalarAsync(ct))! > 0)
                {
                    return false;
                }
            }

            await using (var insert = new SqlCommand(
                $"""
                INSERT INTO app.catalogue_version ({InfoColumns}, bundle)
                VALUES (@version, @semver, @git, 'Validated', @sha, @entries, @validation, @by, @at, NULL, @bundle);
                """,
                connection,
                transaction))
            {
                AgentDatabase.AddAnsi(insert, "@version", 64, info.Version);
                AgentDatabase.AddAnsi(insert, "@semver", 20, info.Semver);
                AgentDatabase.AddAnsi(insert, "@git", 40, info.GitSha);
                insert.Parameters.Add("@sha", SqlDbType.Binary, 32).Value = Convert.FromHexString(info.Sha256);
                AgentDatabase.AddText(insert, "@entries", 1000, JsonSerializer.Serialize(info.Entries, Json));
                AgentDatabase.AddText(insert, "@validation", -1, info.Validation is null ? null : JsonSerializer.Serialize(info.Validation, Json));
                AgentDatabase.AddText(insert, "@by", 100, Cut(info.PublishedBy));
                AgentDatabase.AddTime(insert, "@at", info.PublishedAt);
                insert.Parameters.Add("@bundle", SqlDbType.VarBinary, -1).Value = bundle;
                await insert.ExecuteNonQueryAsync(ct);
            }

            if (activate)
            {
                await ActivateAsync(transaction, info.Version, info.PublishedBy, info.PublishedAt, ct);
            }

            await transaction.CommitAsync(CancellationToken.None);
            return true;
        },
        ct);

    /// <summary>Makes a stored version the only Active one; the one before is Retired.</summary>
    /// <returns>The version before; null when there was none. Throws <see cref="KeyNotFoundException"/> for an unknown version.</returns>
    public Task<string?> ActivateAsync(string version, string by, DateTimeOffset at, CancellationToken ct) => database.UseWithoutTenantAsync(
        async connection =>
        {
            await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            await LockAsync(transaction, ct);
            var before = await ActivateAsync(transaction, version, by, at, ct);
            await transaction.CommitAsync(CancellationToken.None);
            return before;
        },
        ct);

    private static async Task<string?> ActivateAsync(SqlTransaction transaction, string version, string by, DateTimeOffset at, CancellationToken ct)
    {
        await using var command = new SqlCommand(
            """
            DECLARE @before varchar(64) = (SELECT version FROM app.catalogue_version WHERE status = 'Active');
            IF NOT EXISTS (SELECT 1 FROM app.catalogue_version WHERE version = @version)
                SELECT CAST(0 AS bit), @before;
            ELSE
            BEGIN
                UPDATE app.catalogue_version SET status = 'Retired' WHERE status = 'Active' AND version <> @version;
                UPDATE app.catalogue_version SET status = 'Active', activated_by = @by, activated_at = @at WHERE version = @version AND status <> 'Active';
                SELECT CAST(1 AS bit), @before;
            END
            """,
            transaction.Connection,
            transaction);
        AgentDatabase.AddAnsi(command, "@version", 64, version);
        AgentDatabase.AddText(command, "@by", 100, Cut(by));
        AgentDatabase.AddTime(command, "@at", at);
        await using var reader = await command.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);
        var found = reader.GetBoolean(0);
        var before = await reader.IsDBNullAsync(1, ct) ? null : reader.GetString(1);
        return found ? before : throw new KeyNotFoundException(version);
    }

    /// <summary>One publish or activation at a time, on every instance.</summary>
    private static async Task LockAsync(SqlTransaction transaction, CancellationToken ct)
    {
        await using var command = new SqlCommand("sp_getapplock", transaction.Connection, transaction) { CommandType = CommandType.StoredProcedure };
        command.Parameters.Add("@Resource", SqlDbType.NVarChar, 255).Value = "catalogue_version";
        command.Parameters.Add("@LockMode", SqlDbType.VarChar, 32).Value = "Exclusive";
        command.Parameters.Add("@LockTimeout", SqlDbType.Int).Value = 4_000;
        var result = command.Parameters.Add("@Result", SqlDbType.Int);
        result.Direction = ParameterDirection.ReturnValue;
        await command.ExecuteNonQueryAsync(ct);
        if ((int)result.Value < 0)
        {
            throw new RunStoreException("Another catalogue version is being published or activated.");
        }
    }

    private static async Task<int> CountAsync(SqlConnection connection, string table, CancellationToken ct)
    {
#pragma warning disable CA2100 // one of two constant table names
        await using var command = new SqlCommand($"SELECT COUNT(*) FROM {table};", connection);
#pragma warning restore CA2100
        return (int)(await command.ExecuteScalarAsync(ct))!;
    }

    private static CatalogueVersionInfo InfoOf(SqlDataReader reader) => new(
        reader.GetString(0),
        reader.GetString(1),
        reader.GetString(2),
        reader.GetString(3),
        Convert.ToHexStringLower((byte[])reader[4]),
        JsonSerializer.Deserialize<CatalogueEntryCounts>(reader.GetString(5), Json)!,
        reader.IsDBNull(6) ? null : JsonSerializer.Deserialize<CatalogueValidation>(reader.GetString(6), Json),
        reader.GetString(7),
        Utc(reader, 8),
        reader.IsDBNull(9) ? null : Utc(reader, 9));

    private static DateTimeOffset Utc(SqlDataReader reader, int ordinal) => new(DateTime.SpecifyKind(reader.GetDateTime(ordinal), DateTimeKind.Utc));

    private static string Cut(string text) => text.Length <= 100 ? text : text[..100];
}
