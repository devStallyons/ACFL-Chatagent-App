using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Colorfly.Agent.Migrations;

/// <summary>
/// Creates and upgrades the SQLite tenant registry (E02 §6.1, §6.3). <c>PRAGMA user_version</c> is the number of the last
/// applied script; each script runs in its own transaction. Processes that start together wait for each other.
/// </summary>
public static class RegistryMigrator
{
    private const string ScriptPrefix = "Colorfly.Agent.Migrations.Scripts.Registry.";

    /// <summary>
    /// Creates the folder (0700) and the file (0600) when they are missing, then applies the pending scripts. SQLite gives
    /// its -wal and -shm files the permissions of the database file.
    /// </summary>
    /// <exception cref="SqliteException">The file is locked, damaged or not a database.</exception>
    /// <exception cref="InvalidOperationException">The registry was upgraded by a newer version of the agent.</exception>
    public static void Migrate(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        CreateFile(path);

        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false,
            DefaultTimeout = 5,
        }.ConnectionString);
        connection.Open();
        Execute(connection, null, "PRAGMA busy_timeout = 5000; PRAGMA journal_mode = WAL; PRAGMA synchronous = FULL;");

        var scripts = Scripts();
        var version = UserVersion(connection, null);
        if (version > scripts[^1].Number)
        {
            throw new InvalidOperationException("The registry was upgraded by a newer version of the agent.");
        }

        foreach (var (number, resource) in scripts.Where(s => s.Number > version))
        {
            using var transaction = connection.BeginTransaction(deferred: false);
            if (UserVersion(connection, transaction) >= number)
            {
                continue; // another process was faster
            }

            Execute(connection, transaction, Read(resource));
            Execute(connection, transaction, string.Create(CultureInfo.InvariantCulture, $"PRAGMA user_version = {number};"));
            transaction.Commit();
        }
    }

    private static void CreateFile(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("The registry needs Unix file permissions; run the agent in its container.");
        }

        if (Path.GetDirectoryName(Path.GetFullPath(path)) is { } folder)
        {
            Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        if (File.Exists(path))
        {
            return;
        }

        try
        {
            using var file = new FileStream(path, new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
            });
        }
        catch (IOException) when (File.Exists(path))
        {
            // Another process has just created it.
        }
    }

    private static List<(int Number, string Resource)> Scripts() =>
        typeof(RegistryMigrator).Assembly.GetManifestResourceNames()
            .Where(name => name.StartsWith(ScriptPrefix, StringComparison.Ordinal))
            .Select(name => (Number: int.Parse(name.AsSpan(ScriptPrefix.Length, 4), NumberStyles.None, CultureInfo.InvariantCulture), Resource: name))
            .OrderBy(s => s.Number)
            .ToList();

    private static string Read(string resource)
    {
        using var reader = new StreamReader(typeof(RegistryMigrator).Assembly.GetManifestResourceStream(resource)!);
        return reader.ReadToEnd();
    }

    private static long UserVersion(SqliteConnection connection, SqliteTransaction? transaction)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "PRAGMA user_version;";
        return (long)command.ExecuteScalar()!;
    }

    private static void Execute(SqliteConnection connection, SqliteTransaction? transaction, string sql)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
