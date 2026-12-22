using System.Data;
using System.Text.Json;
using Colorfly.Agent.Core.Admin;
using Colorfly.Agent.Infrastructure.Runs;
using Microsoft.Data.SqlClient;
using static Colorfly.Agent.Infrastructure.Runs.AgentDatabase;

namespace Colorfly.Agent.Infrastructure.Admin;

/// <summary><c>app.admin_idempotency</c> in the agent database, shared by all instances.</summary>
internal sealed class SqlIdempotencyStore(AgentDatabase database, TimeProvider time) : IIdempotencyStore
{
    public Task<StoredResponse?> ClaimAsync(string adminKeyId, string key, byte[] requestHash, CancellationToken ct) =>
        database.UseWithoutTenantAsync(
            async connection =>
            {
                var now = time.GetUtcNow();
                await using var command = new SqlCommand(
                    """
                    SET XACT_ABORT ON;
                    BEGIN TRANSACTION;
                    DELETE FROM app.admin_idempotency WHERE created_at < @expired;
                    INSERT INTO app.admin_idempotency (admin_key_id, idempotency_key, request_hash, created_at)
                    SELECT @adminKey, @key, @hash, @now
                    WHERE NOT EXISTS (
                        SELECT 1 FROM app.admin_idempotency WITH (UPDLOCK, HOLDLOCK) WHERE admin_key_id = @adminKey AND idempotency_key = @key);
                    DECLARE @claimed bit = IIF(@@ROWCOUNT = 1, 1, 0);
                    COMMIT;
                    SELECT @claimed, request_hash, status_code, content_type, response_body, response_headers
                    FROM app.admin_idempotency WHERE admin_key_id = @adminKey AND idempotency_key = @key;
                    """,
                    connection);
                Bind(command, adminKeyId, key);
                command.Parameters.Add("@hash", SqlDbType.Binary, 32).Value = requestHash;
                AddTime(command, "@now", now);
                AddTime(command, "@expired", now - IIdempotencyStore.Lifetime);
                await using var reader = await command.ExecuteReaderAsync(ct);
                if (!await reader.ReadAsync(ct) || reader.GetBoolean(0))
                {
                    return null;
                }

                var headers = reader.IsDBNull(5) ? [] : JsonSerializer.Deserialize<Dictionary<string, string>>(reader.GetString(5)) ?? [];
                return new StoredResponse(
                    reader.IsDBNull(2) ? null : reader.GetInt16(2),
                    reader.IsDBNull(3) ? null : reader.GetString(3),
                    reader.IsDBNull(4) ? null : reader.GetString(4),
                    headers,
                    (byte[])reader.GetValue(1));
            },
            ct);

    public Task CompleteAsync(string adminKeyId, string key, StoredResponse response, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(response);
        return database.UseWithoutTenantAsync(
            async connection =>
            {
                await using var command = new SqlCommand(
                    """
                    UPDATE app.admin_idempotency SET status_code = @status, content_type = @type, response_body = @body, response_headers = @headers
                    WHERE admin_key_id = @adminKey AND idempotency_key = @key;
                    """,
                    connection);
                Bind(command, adminKeyId, key);
                command.Parameters.Add("@status", SqlDbType.SmallInt).Value = (object?)response.Status ?? DBNull.Value;
                AddText(command, "@type", 100, response.ContentType);
                AddText(command, "@body", -1, response.Body);
                AddText(command, "@headers", 2000, JsonSerializer.Serialize(response.Headers));
                return await command.ExecuteNonQueryAsync(ct);
            },
            ct);
    }

    public Task ReleaseAsync(string adminKeyId, string key, CancellationToken ct) =>
        database.UseWithoutTenantAsync(
            async connection =>
            {
                await using var command = new SqlCommand(
                    "DELETE FROM app.admin_idempotency WHERE admin_key_id = @adminKey AND idempotency_key = @key AND status_code IS NULL;", connection);
                Bind(command, adminKeyId, key);
                return await command.ExecuteNonQueryAsync(ct);
            },
            ct);

    private static void Bind(SqlCommand command, string adminKeyId, string key)
    {
        AddAnsi(command, "@adminKey", 8, adminKeyId);
        AddText(command, "@key", 100, key);
    }
}
