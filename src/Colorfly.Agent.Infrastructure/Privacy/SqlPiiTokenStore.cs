using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Colorfly.Agent.Core.Privacy;
using Colorfly.Agent.Core.Runs;
using Colorfly.Agent.Infrastructure.Runs;
using Colorfly.Agent.Infrastructure.Tenancy;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.SqlClient;
using static Colorfly.Agent.Infrastructure.Runs.AgentDatabase;

namespace Colorfly.Agent.Infrastructure.Privacy;

/// <summary>
/// The token maps in <c>app.pii_token_map</c> (E15 §6.1, BR-SEC-E15-06, DR-0153): the value encrypted with Data Protection
/// under the purpose <c>Colorfly.Pii.TokenMap.v1</c>, the tenant and the thread, and an HMAC of it to find the same value
/// again. Neither the value nor a part of it is ever stored in plain text.
/// </summary>
internal sealed class SqlPiiTokenStore(AgentDatabase database, IDataProtectionProvider provider, KeyRing keyRing, SecretHasher hasher, TimeProvider time)
    : IPiiTokenStore
{
    private const string Purpose = "Colorfly.Pii.TokenMap.v1";
    private const int MaxValueBytes = 1024;

    private readonly Lazy<byte[]> hashKey = new(() => hasher.TryGetPepper(hasher.CurrentVersion, out var pepper)
        ? HKDF.DeriveKey(HashAlgorithmName.SHA256, pepper, 32, info: Encoding.ASCII.GetBytes("colorfly.pii.token_map.value_hash.v1"))
        : throw new RunStoreException("The secret pepper is not set, so the PII token map cannot be used."));

    public async Task<IReadOnlyList<PiiToken>> GetOrAddAsync(Guid tenantId, string threadId, IReadOnlyList<PiiValue> values, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(values);
        if (values.Count == 0)
        {
            return [];
        }

        var hashes = values.Select(value => HashOf(tenantId, threadId, value.Value)).ToList();
        var protector = ProtectorOf(tenantId, threadId);
        var encrypted = values.Select(value => Protect(protector, value.Value)).ToList();
        return await database.UseAsync(
            tenantId,
            async connection =>
            {
                await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.Serializable, ct);
                var known = new Dictionary<string, (string Token, PiiKind Kind)>(StringComparer.Ordinal);
                var last = 0;
                await using (var read = CommandOf(connection, transaction, tenantId, threadId,
                    "SELECT token, kind, value_hash, seq FROM app.pii_token_map WITH (UPDLOCK, HOLDLOCK) WHERE tenant_id = @tenant AND thread_id = @thread;"))
                {
                    await using var reader = await read.ExecuteReaderAsync(ct);
                    while (await reader.ReadAsync(ct))
                    {
                        known[Convert.ToHexString((byte[])reader.GetValue(2))] = (reader.GetString(0), PiiKinds.Parse(reader.GetString(1)) ?? PiiKind.Other);
                        last = Math.Max(last, reader.GetInt32(3));
                    }
                }

                var tokens = new List<PiiToken>(values.Count);
                for (var i = 0; i < values.Count; i++)
                {
                    var key = Convert.ToHexString(hashes[i]);
                    if (!known.TryGetValue(key, out var found))
                    {
                        found = (PiiTokens.Format(values[i].Kind, ++last), values[i].Kind);
                        await using var insert = CommandOf(connection, transaction, tenantId, threadId,
                            """
                            INSERT INTO app.pii_token_map (tenant_id, thread_id, token, seq, kind, value_hash, value_enc, created_at)
                            VALUES (@tenant, @thread, @token, @seq, @kind, @hash, @value, @now);
                            """);
                        AddAnsi(insert, "@token", 40, found.Token);
                        AddInt(insert, "@seq", last);
                        AddAnsi(insert, "@kind", 10, PiiKinds.NameOf(found.Kind));
                        insert.Parameters.Add("@hash", SqlDbType.Binary, 32).Value = hashes[i];
                        insert.Parameters.Add("@value", SqlDbType.VarBinary, MaxValueBytes).Value = encrypted[i];
                        AddTime(insert, "@now", time.GetUtcNow());
                        await insert.ExecuteNonQueryAsync(ct);
                        known[key] = found;
                    }

                    tokens.Add(new(found.Token, found.Kind, values[i].Value));
                }

                await transaction.CommitAsync(ct);
                return (IReadOnlyList<PiiToken>)tokens;
            },
            ct);
    }

    public async Task<IReadOnlyList<PiiToken>> FindAsync(Guid tenantId, string threadId, IReadOnlyCollection<string> tokens, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(tokens);
        if (tokens.Count == 0)
        {
            return [];
        }

        var rows = await database.UseAsync(
            tenantId,
            async connection =>
            {
                await using var command = CommandOf(connection, null, tenantId, threadId,
                    """
                    SELECT token, kind, value_enc FROM app.pii_token_map
                    WHERE tenant_id = @tenant AND thread_id = @thread AND token IN (SELECT [value] FROM OPENJSON(@tokens));
                    """);
                AddText(command, "@tokens", -1, JsonSerializer.Serialize(tokens));
                await using var reader = await command.ExecuteReaderAsync(ct);
                var found = new List<(string Token, string Kind, byte[] Value)>();
                while (await reader.ReadAsync(ct))
                {
                    found.Add((reader.GetString(0), reader.GetString(1), (byte[])reader.GetValue(2)));
                }

                return found;
            },
            ct);
        var protector = ProtectorOf(tenantId, threadId);
        return [.. rows.Select(row => new PiiToken(row.Token, PiiKinds.Parse(row.Kind) ?? PiiKind.Other, Unprotect(protector, row.Value)))];
    }

    private IDataProtector ProtectorOf(Guid tenantId, string threadId)
    {
        try
        {
            keyRing.EnsureUsable();
            return provider.CreateProtector(Purpose, tenantId.ToString("D"), threadId);
        }
        catch (Exception ex) when (ex is CryptographicException or RegistryException)
        {
            throw new RunStoreException("The PII token map cannot be encrypted or decrypted: check the key ring.");
        }
    }

    private static byte[] Protect(IDataProtector protector, string value)
    {
        try
        {
            var encrypted = protector.Protect(Encoding.UTF8.GetBytes(value));
            return encrypted.Length <= MaxValueBytes ? encrypted : throw new RunStoreException("A value is too long for the PII token map.");
        }
        catch (CryptographicException)
        {
            throw new RunStoreException("The PII token map cannot be encrypted: check the key ring.");
        }
    }

    private static string Unprotect(IDataProtector protector, byte[] value)
    {
        try
        {
            return Encoding.UTF8.GetString(protector.Unprotect(value));
        }
        catch (CryptographicException)
        {
            throw new RunStoreException("The PII token map cannot be decrypted: check the key ring.");
        }
    }

    // Tenant and thread are part of the HMAC: the same value has another hash in every thread.
    private byte[] HashOf(Guid tenantId, string threadId, string value) =>
        HMACSHA256.HashData(hashKey.Value, Encoding.UTF8.GetBytes($"{tenantId:D}\n{threadId}\n{value}"));

    private static SqlCommand CommandOf(SqlConnection connection, SqlTransaction? transaction, Guid tenantId, string threadId, string sql)
    {
#pragma warning disable CA2100 // every caller passes a constant text
        var command = new SqlCommand(sql, connection, transaction);
#pragma warning restore CA2100
        command.Parameters.Add("@tenant", SqlDbType.UniqueIdentifier).Value = tenantId;
        AddText(command, "@thread", 64, threadId);
        return command;
    }
}
