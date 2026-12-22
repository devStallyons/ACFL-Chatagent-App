using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Colorfly.Agent.Core.Admin;
using Colorfly.Agent.Core.Audit;
using Colorfly.Agent.Core.Tenancy;
using Colorfly.Agent.Infrastructure.Tenancy;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

namespace Colorfly.Agent.Infrastructure.Admin;

/// <summary>
/// The table <c>admin_key</c> of the registry file (DR-0151). The secret is never stored or logged: the row has
/// HMAC-SHA256(<c>Admin:KeyPepper</c>, secret), compared in constant time (BR-ADM-E14-02).
/// </summary>
internal sealed partial class AdminKeyStore(RegistryStore registry, IAuditLog audit, IOptions<AdminOptions> options, TimeProvider time) : IAdminKeyStore
{
    private const string TimeFormat = "yyyy-MM-dd'T'HH:mm:ss.fff'Z'";
    private const string Columns = "key_id, name, created_at, last_used_at, revoked_at";

    /// <summary>A successful use is written at most this often, so that every request does not lock the file.</summary>
    private static readonly TimeSpan LastUsedPrecision = TimeSpan.FromMinutes(1);

    private readonly byte[]? pepper = options.Value.PepperBytes();

    public Task<AdminKeyCreated> CreateAsync(string name, Actor actor, CancellationToken ct) => TranslateAsync(async () =>
    {
        RequireActor(actor);
        name = name?.Trim() ?? string.Empty;
        if (!NamePattern().IsMatch(name))
        {
            throw Invalid("name", $"must have 1 to {IAdminKeyStore.MaxName} printable ASCII characters");
        }

        var key = RequirePepper();
        var (keyId, whole) = AdminKey.New();
        if (!AdminKey.TryParse(whole.Reveal(), out _, out var secret))
        {
            throw new InvalidOperationException("A new admin key does not have the form of a key.");
        }

        var now = Now();
        var info = new AdminKeyInfo(keyId, name, now, null, null);

        using var connection = registry.OpenPrepared();
        using var transaction = RegistryStore.Guard(() => connection.BeginTransaction(deferred: false));
        if (ReadAll(connection, transaction).Any(k => k.RevokedAt is null && k.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
        {
            throw new TenantAdminException(TenantAdminError.Conflict, "A valid key with this name exists. Revoke it first or choose another name.");
        }

        Execute(connection, transaction, "INSERT INTO admin_key (key_id, name, secret_hash, created_at, created_by) VALUES (@id, @name, @hash, @at, @by);", command =>
        {
            command.Parameters.AddWithValue("@id", keyId);
            command.Parameters.AddWithValue("@name", name);
            command.Parameters.AddWithValue("@hash", Hash(key, secret));
            command.Parameters.AddWithValue("@at", Format(now));
            command.Parameters.AddWithValue("@by", actor.Name);
        });

        // Fail closed (BR-TEN-E02-19): without its audit event the key does not exist.
        await audit.WriteEventAsync(Event("admin.key.created", actor, info), CancellationToken.None);
        RegistryStore.Guard(transaction.Commit);
        return new AdminKeyCreated(info, whole);
    });

    public Task<IReadOnlyList<AdminKeyInfo>> ListAsync(CancellationToken ct) => TranslateAsync<IReadOnlyList<AdminKeyInfo>>(() =>
    {
        ct.ThrowIfCancellationRequested();
        using var connection = registry.OpenPrepared();
        return Task.FromResult<IReadOnlyList<AdminKeyInfo>>(ReadAll(connection, null));
    });

    public Task<AdminKeyInfo> RevokeAsync(string keyId, Actor actor, CancellationToken ct) => TranslateAsync(async () =>
    {
        RequireActor(actor);
        if (!AdminKey.IsKeyId(keyId))
        {
            throw Invalid("id", "must be the 8 letters and digits after ak_");
        }

        using var connection = registry.OpenPrepared();
        using var transaction = RegistryStore.Guard(() => connection.BeginTransaction(deferred: false));
        var key = ReadAll(connection, transaction).FirstOrDefault(k => k.KeyId == keyId)
            ?? throw new TenantAdminException(TenantAdminError.NotFound, "There is no admin key with this id.");
        if (key.RevokedAt is not null)
        {
            await audit.WriteEventAsync(Event("admin.key.revoked", actor, key) with { Outcome = AuditOutcome.NoOp }, ct);
            return key;
        }

        var revoked = key with { RevokedAt = Now() };
        Execute(connection, transaction, "UPDATE admin_key SET revoked_at = @at, revoked_by = @by WHERE key_id = @id;", command =>
        {
            command.Parameters.AddWithValue("@id", keyId);
            command.Parameters.AddWithValue("@at", Format(revoked.RevokedAt!.Value));
            command.Parameters.AddWithValue("@by", actor.Name);
        });
        await audit.WriteEventAsync(Event("admin.key.revoked", actor, revoked), CancellationToken.None);
        RegistryStore.Guard(transaction.Commit);
        return revoked;
    });

    public Task<AdminKeyInfo?> VerifyAsync(string? presented, CancellationToken ct) =>
        TranslateAsync(() => Task.FromResult(Verify(presented, ct)));

    private AdminKeyInfo? Verify(string? presented, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var wellFormed = AdminKey.TryParse(presented, out var keyId, out var secret);
        var key = pepper ?? new byte[32]; // without a pepper no key is valid, after the same work
        var actual = Hash(key, wellFormed ? secret : string.Empty);

        byte[]? stored = null;
        AdminKeyInfo? info = null;
        if (wellFormed)
        {
            using var connection = registry.OpenPrepared();
            (info, stored) = RegistryStore.Guard(() =>
            {
                using var command = connection.CreateCommand();
                command.CommandText = $"SELECT {Columns}, secret_hash FROM admin_key WHERE key_id = @id;";
                command.Parameters.AddWithValue("@id", keyId);
                using var reader = command.ExecuteReader();
                return reader.Read() ? (Read(reader), (byte[])reader.GetValue(5)) : ((AdminKeyInfo?)null, (byte[]?)null);
            });
        }

        var match = CryptographicOperations.FixedTimeEquals(actual, stored ?? new byte[actual.Length]);
        if (!match || pepper is null || info is null || info.RevokedAt is not null)
        {
            return null;
        }

        var now = Now();
        if (info.LastUsedAt is not { } last || now - last >= LastUsedPrecision)
        {
            TryMarkUsed(info.KeyId, now);
            info = info with { LastUsedAt = now };
        }

        return info;
    }

    /// <summary>The same rule as for the tenant commands (E02 §5.1): 1-128 printable ASCII characters.</summary>
    private static void RequireActor(Actor actor)
    {
        ArgumentNullException.ThrowIfNull(actor);
        if (actor.Name is not { Length: >= 1 and <= 128 } name || string.IsNullOrWhiteSpace(name) || !name.All(c => c is >= ' ' and <= '~'))
        {
            throw Invalid("actor", "must have 1 to 128 printable ASCII characters");
        }
    }

    private static byte[] Hash(byte[] key, string secret) => HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(secret));

    private static TenantAdminException Invalid(string field, string message) =>
        new(TenantAdminError.ValidationFailed, "Nothing was changed.") { Fields = [new(field, message)] };

    private static AuditEvent Event(string type, Actor actor, AdminKeyInfo key) => new(type, actor.Name, AuditOutcome.Succeeded)
    {
        Payload = new Dictionary<string, object?>
        {
            ["actorType"] = actor.Type == ActorType.Cli ? "cli" : actor.Type == ActorType.AdminApi ? "adminApi" : "system",
            ["osUser"] = actor.OsUser,
            ["keyId"] = key.KeyId,
            ["name"] = key.Name,
        },
    };

    private static List<AdminKeyInfo> ReadAll(SqliteConnection connection, SqliteTransaction? transaction) => RegistryStore.Guard(() =>
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"SELECT {Columns} FROM admin_key ORDER BY created_at, key_id;";
        using var reader = command.ExecuteReader();
        var keys = new List<AdminKeyInfo>();
        while (reader.Read())
        {
            keys.Add(Read(reader));
        }

        return keys;
    });

    private static AdminKeyInfo Read(SqliteDataReader reader) =>
        new(reader.GetString(0), reader.GetString(1), Parse(reader.GetString(2))!.Value, Parse(Text(reader, 3)), Parse(Text(reader, 4)));

    private static string? Text(SqliteDataReader reader, int column) => reader.IsDBNull(column) ? null : reader.GetString(column);

    private static DateTimeOffset? Parse(string? text) =>
        text is null ? null : DateTimeOffset.ParseExact(text, TimeFormat, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);

    private static string Format(DateTimeOffset value) => value.UtcDateTime.ToString(TimeFormat, CultureInfo.InvariantCulture);

    private static void Execute(SqliteConnection connection, SqliteTransaction transaction, string sql, Action<SqliteCommand> bind) => RegistryStore.Guard(() =>
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        bind(command);
        return command.ExecuteNonQuery();
    });

    private static async Task<T> TranslateAsync<T>(Func<Task<T>> action)
    {
        try
        {
            return await action();
        }
        catch (AuditWriteException ex)
        {
            throw new TenantAdminException(TenantAdminError.AuditUnavailable, ex.Message);
        }
        catch (RegistryException ex)
        {
            throw new TenantAdminException(
                ex.Problem == RegistryProblem.Duplicate ? TenantAdminError.Conflict : TenantAdminError.RegistryUnavailable, ex.Message);
        }
    }

    [GeneratedRegex(@"^[\x20-\x7E]{1,100}\z", RegexOptions.CultureInvariant)]
    private static partial Regex NamePattern();

    private byte[] RequirePepper() => pepper ?? throw new TenantAdminException(
        TenantAdminError.RegistryUnavailable, $"{AdminOptions.PepperSetting} is not set or shorter than 32 bytes; no admin key can be made.");

    /// <summary>Best effort: a locked file must not refuse a valid key.</summary>
    private void TryMarkUsed(string keyId, DateTimeOffset now)
    {
        try
        {
            using var connection = registry.OpenPrepared();
            RegistryStore.Guard(() =>
            {
                using var command = connection.CreateCommand();
                command.CommandText = "UPDATE admin_key SET last_used_at = @at WHERE key_id = @id;";
                command.Parameters.AddWithValue("@id", keyId);
                command.Parameters.AddWithValue("@at", Format(now));
                return command.ExecuteNonQuery();
            });
        }
        catch (RegistryException)
        {
            // The next use tries again.
        }
    }

    private DateTimeOffset Now()
    {
        var now = time.GetUtcNow();
        return now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMillisecond));
    }
}
