using System.Globalization;
using System.Security.Cryptography;
using Colorfly.Agent.Core.Audit;
using Colorfly.Agent.Core.Tenancy;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

namespace Colorfly.Agent.Infrastructure.Tenancy;

/// <summary>
/// <c>registry backup</c> (E02 §3.7 UC-TEN-06): the SQLite online backup of the registry into a new file of mode 0600,
/// checked with <c>PRAGMA integrity_check</c>, then audited as <c>registry.backup</c> with path, size and SHA-256. The
/// copy is a single file (journal mode DELETE); the service sets WAL again when it opens a restored file.
/// </summary>
internal sealed class RegistryBackup(RegistryStore store, IOptions<RegistryOptions> options, IAuditLog audit, TimeProvider time) : IRegistryBackup
{
    private const UnixFileMode PrivateFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const UnixFileMode PrivateFolder = PrivateFile | UnixFileMode.UserExecute;

    public async Task<BackupResult> BackupAsync(string? destination, Actor actor, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(actor);
        var path = TargetOf(string.IsNullOrWhiteSpace(destination) ? options.Value.BackupFolder + "/" : destination, time.GetUtcNow());
        Create(path);
        try
        {
            Copy(path);
        }
        catch
        {
            File.Delete(path);
            throw;
        }

        ct.ThrowIfCancellationRequested();
        var size = new FileInfo(path).Length;
        string sha256;
        await using (var file = File.OpenRead(path))
        {
            sha256 = Convert.ToHexStringLower(await SHA256.HashDataAsync(file, ct));
        }

        var payload = new Dictionary<string, object?>
        {
            ["actorType"] = actor.Type switch { ActorType.Cli => "cli", ActorType.AdminApi => "adminApi", _ => "system" },
            ["path"] = path,
            ["sha256"] = sha256,
            ["sizeBytes"] = size,
        };
        if (actor.OsUser is not null)
        {
            payload["osUser"] = actor.OsUser;
        }

        try
        {
            await audit.WriteEventAsync(new("registry.backup", actor.Name, AuditOutcome.Succeeded) { Payload = payload }, ct);
        }
        catch (AuditWriteException ex)
        {
            // The copy is sound and kept: it is a backup like any other, only the audit row is missing.
            throw new TenantAdminException(TenantAdminError.AuditUnavailable, $"{ex.Message} The backup {path} was written but not audited.");
        }

        return new(path, size, sha256);
    }

    /// <summary>A folder (existing, or named with a trailing slash) gets a file named by the time; anything else is the file.</summary>
    private static string TargetOf(string destination, DateTimeOffset now)
    {
        var full = Path.GetFullPath(destination);
        var folder = Path.EndsInDirectorySeparator(destination) || Directory.Exists(full);
        return folder
            ? Path.Combine(full, string.Create(CultureInfo.InvariantCulture, $"tenants-{now.UtcDateTime:yyyyMMdd'T'HHmmss'Z'}.db"))
            : full;
    }

    /// <summary>The empty file with mode 0600 before SQLite writes to it; an existing file is never replaced.</summary>
    private static void Create(string path)
    {
        try
        {
            var folder = Path.GetDirectoryName(path)!;
            if (!Directory.Exists(folder))
            {
                if (OperatingSystem.IsWindows())
                {
                    Directory.CreateDirectory(folder);
                }
                else
                {
                    Directory.CreateDirectory(folder, PrivateFolder);
                }
            }

            var create = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows())
            {
                create.UnixCreateMode = PrivateFile;
            }

            using var file = new FileStream(path, create);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new TenantAdminException(
                TenantAdminError.RegistryUnavailable,
                $"The destination {path} cannot be written to or exists already ({ex.GetType().Name}). Nothing was created.");
        }
    }

    private void Copy(string path)
    {
        try
        {
            using (var source = store.OpenPrepared())
            using (var copy = Open(path))
            {
                RegistryStore.Guard(() => source.BackupDatabase(copy));
            }

            using var check = Open(path);
            using var command = check.CreateCommand();
            command.CommandText = "PRAGMA journal_mode = DELETE;";
            RegistryStore.Guard(() => command.ExecuteNonQuery());
            command.CommandText = "PRAGMA integrity_check;";
            if (RegistryStore.Guard(() => command.ExecuteScalar()) is not "ok")
            {
                throw new TenantAdminException(
                    TenantAdminError.RegistryUnavailable, "The integrity check of the copy failed. The copy was deleted; nothing was created.");
            }
        }
        catch (RegistryException ex)
        {
            throw new TenantAdminException(TenantAdminError.RegistryUnavailable, ex.Message + " Nothing was created.");
        }
    }

    // Not pooled, so that the file is closed when the connection is disposed.
    private static SqliteConnection Open(string path)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false,
        }.ConnectionString);
        RegistryStore.Guard(connection.Open);
        return connection;
    }
}
