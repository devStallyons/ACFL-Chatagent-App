using System.Globalization;
using Colorfly.Agent.Core.Audit;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

namespace Colorfly.Agent.Infrastructure.Tenancy;

/// <summary>Creates and upgrades the registry file at this path.</summary>
internal sealed record RegistryMigration(Action<string> Apply);

/// <summary>
/// The SQLite file <c>tenants.db</c> (E02 §6). Every method throws <see cref="RegistryException"/> when the file cannot be
/// used, after at most 5 s for a locked one.
/// </summary>
internal sealed class RegistryStore(IOptions<RegistryOptions> options, RegistryMigration migration, IAuditLog audit)
{
    private const int BusySeconds = 5;

    private readonly Lock preparing = new();
    private readonly string path = options.Value.Path;
    private volatile bool prepared;

    /// <summary>Checks the file permissions, applies pending scripts and checks the file for damage, once per process.</summary>
    public void Prepare()
    {
        if (prepared)
        {
            return;
        }

        lock (preparing)
        {
            if (prepared)
            {
                return;
            }

            CheckPermissions(); // before the file is opened the first time
            Guard(() => migration.Apply(path));
            CheckPermissions();
            using var connection = Open();
            if (Guard(() => Scalar(connection, "PRAGMA integrity_check;")) is not "ok")
            {
                throw Damaged();
            }

            prepared = true;
        }
    }

    public long ReadGeneration()
    {
        Prepare();
        using var connection = Open();
        return Guard(() => ReadGeneration(connection, null));
    }

    /// <summary>All tenants, deleted ones included, and the generation they belong to.</summary>
    public (long Generation, IReadOnlyList<TenantRow> Tenants) ReadAll()
    {
        Prepare();
        using var connection = Open();
        return Guard(() =>
        {
            using var transaction = connection.BeginTransaction(deferred: true); // one state of the file for both reads
            return (ReadGeneration(connection, transaction), (IReadOnlyList<TenantRow>)Select(connection, transaction, null, null));
        });
    }

    public TenantRow? Find(string identifier) => FindBy("identifier", identifier);

    public TenantRow? Find(Guid tenantId) => FindBy("tenant_id", tenantId.ToString("D"));

    /// <summary>Starts a change. From here on no other process can write until the result is disposed.</summary>
    public RegistryChange BeginChange()
    {
        Prepare();
        var connection = Open();
        try
        {
            return new(connection, Guard(() => connection.BeginTransaction(deferred: false)), audit);
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    /// <summary>An open connection to the prepared file, for its tables other than the tenants (admin keys, DR-0151).</summary>
    public SqliteConnection OpenPrepared()
    {
        Prepare();
        return Open();
    }

    internal static T Guard<T>(Func<T> action)
    {
        try
        {
            return action();
        }
        catch (SqliteException ex)
        {
            throw Translate(ex);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new RegistryException(RegistryProblem.Unavailable, $"The registry file cannot be accessed ({ex.GetType().Name}).");
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or System.Text.Json.JsonException)
        {
            // The message can quote the value, so it is not passed on.
            throw new RegistryException(RegistryProblem.Refused, "The registry contains a value that is not valid.");
        }
        catch (Exception ex) when (ex is InvalidOperationException or PlatformNotSupportedException)
        {
            throw new RegistryException(RegistryProblem.Refused, ex.Message);
        }
    }

    internal static void Guard(Action action) => Guard(() =>
    {
        action();
        return true;
    });

    internal static long ReadGeneration(SqliteConnection connection, SqliteTransaction? transaction)
    {
        var value = Scalar(connection, "SELECT value FROM registry_meta WHERE key = 'generation';", transaction) as string;
        return long.Parse(value ?? string.Empty, NumberStyles.None, CultureInfo.InvariantCulture);
    }

    internal static List<TenantRow> Select(SqliteConnection connection, SqliteTransaction? transaction, string? column, string? value)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"SELECT {TenantRow.Columns} FROM tenant";
        if (column is not null)
        {
            command.CommandText += $" WHERE {column} = @value"; // the column is a constant of this class
            command.Parameters.AddWithValue("@value", value);
        }

        command.CommandText += " ORDER BY created_at, identifier;";
        using var reader = command.ExecuteReader();
        var rows = new List<TenantRow>();
        while (reader.Read())
        {
            rows.Add(TenantRow.Read(reader));
        }

        return rows;
    }

    private static object? Scalar(SqliteConnection connection, string sql, SqliteTransaction? transaction = null)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    private static RegistryException Translate(SqliteException ex) => ex.SqliteErrorCode switch
    {
        5 or 6 => new(RegistryProblem.Unavailable, $"The registry is locked by another process for more than {BusySeconds} s."),
        11 or 26 => Damaged(),
        19 => new(RegistryProblem.Duplicate, "The change breaks a rule of the registry."),
        var code => new(RegistryProblem.Unavailable, $"The registry cannot be used: SQLite error {code}."),
    };

    private static RegistryException Damaged() =>
        new(RegistryProblem.Refused, "The registry file is damaged. Restore the latest backup.");

    private TenantRow? FindBy(string column, string value)
    {
        Prepare();
        using var connection = Open();
        return Guard(() => Select(connection, null, column, value)).SingleOrDefault();
    }

    // Not pooled: a pooled connection would keep an old file open after a restore. -wal and -shm then come and go.
    private SqliteConnection Open() => Guard(() =>
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false,
            DefaultTimeout = BusySeconds,
        }.ConnectionString);
        try
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA busy_timeout = 5000; PRAGMA journal_mode = WAL; PRAGMA foreign_keys = ON; PRAGMA synchronous = FULL;";
            command.ExecuteNonQuery();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    });

    private void CheckPermissions()
    {
        var folder = Path.GetDirectoryName(path)!;
        if (Guard(() => PrivateFiles.FindProblems(folder)) is { Count: > 0 } problems)
        {
            throw new RegistryException(RegistryProblem.Refused, $"The registry is not private: {string.Join(' ', problems)}");
        }
    }
}
