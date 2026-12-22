using System.Data;
using System.Diagnostics;
using System.Globalization;
using DbUp;
using DbUp.Builder;
using DbUp.Engine;
using DbUp.Engine.Output;
using DbUp.Engine.Transactions;
using DbUp.Helpers;
using DbUp.SqlServer;
using Hangfire.SqlServer;
using Microsoft.Data.SqlClient;

namespace Colorfly.Agent.Migrations;

/// <summary>
/// DbUp-based runner (UC-OPS-05). Steps: ensure the database (only with <c>createIfMissing</c>, which needs
/// dbcreator), connect, run pending agent scripts each in its own transaction, journaled in
/// <c>ops.SchemaVersions</c>, install or upgrade Hangfire, re-run every grant script. Without
/// <c>createIfMissing</c> it needs no more than db_owner on the agent database. An application lock in that
/// database makes migrations started at the same time run one after the other.
/// </summary>
public sealed class DbUpMigrationRunner(MigrationOptions options) : IMigrationRunner
{
    public const string JournalSchema = "ops";
    public const string JournalTable = "SchemaVersions";
    public const string HangfireSchema = "hangfire";

    /// <summary>Application lock held while a migrate runs; also taken in <c>master</c> while the database is created.</summary>
    public const string LockResource = "colorfly-agent-migrate";

    public async Task<MigrationReport> MigrateAsync(string connectionString, bool createIfMissing, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        var applied = new List<string>();
        try
        {
            return await MigrateAsync(connectionString, createIfMissing, applied, ct);
        }
        catch (MigrationFailedException ex) when (applied.Count > 0)
        {
            throw new MigrationFailedException(ex.ScriptName, ex.SqlErrorNumber, ex.InnerException!) { AppliedScripts = applied };
        }
    }

    private async Task<MigrationReport> MigrateAsync(string connectionString, bool createIfMissing, List<string> applied, CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();

        try
        {
            connectionString = WithoutPoolBlocking(connectionString);
        }
        catch (ArgumentException ex)
        {
            throw new MigrationFailedException("(connect)", 0, ex);
        }

        if (createIfMissing)
        {
            // Two runs can both find the database missing, and there is no agent database to hold the lock yet.
            var master = new SqlConnectionStringBuilder(connectionString) { InitialCatalog = "master" }.ConnectionString;
            await using var creation = await LockAsync(master, "(ensure-database)", ct);
            ct.ThrowIfCancellationRequested();
            Step("(ensure-database)", () => EnsureDatabase.For.SqlDatabase(
                connectionString, SilentLog.Instance, (int)options.CommandTimeout.TotalSeconds));
        }

        await using var session = await LockAsync(connectionString, "(connect)", ct);

        // DbUp creates its journal table before running the first script, so its schema must exist already.
        await StepAsync("(journal)", async () =>
        {
            await using var command = new SqlCommand(
                $"IF SCHEMA_ID(N'{JournalSchema}') IS NULL EXEC(N'CREATE SCHEMA {JournalSchema} AUTHORIZATION dbo');",
                session);
            await command.ExecuteNonQueryAsync(ct);
        }, ct);

        ct.ThrowIfCancellationRequested();
        UpgradeEngine agent = null!;
        var discovered = 0;
        Step("(scripts)", () =>
        {
            agent = Builder(connectionString, options.AgentScriptPrefix)
                .JournalTo((connections, log) => new UtcSqlTableJournal(connections, log, JournalSchema, JournalTable))
                .Build();
            discovered = agent.GetDiscoveredScripts().Count;
        });
        Upgrade(agent, options.AgentScriptPrefix, script => script ?? "(journal)", applied);

        // Ledger verification (sys.sp_verify_database_ledger, E13 BR-AUD-E13-05) needs snapshot isolation. ALTER DATABASE
        // cannot run in the transaction of a script, so it is a step of its own, which does nothing once it is on.
        await StepAsync("(ledger)", async () =>
        {
            await using var command = new SqlCommand(
                """
                IF EXISTS (SELECT 1 FROM sys.databases WHERE database_id = DB_ID() AND snapshot_isolation_state = 0)
                    ALTER DATABASE CURRENT SET ALLOW_SNAPSHOT_ISOLATION ON;
                """,
                session);
            command.CommandTimeout = (int)options.CommandTimeout.TotalSeconds;
            await command.ExecuteNonQueryAsync(ct);
        }, ct);

        var hangfire = string.Empty;
        int? hangfireVersion = null;
        if (options.InstallHangfireSchema)
        {
            await StepAsync("(hangfire)", async () =>
            {
                await using var connection = new SqlConnection(connectionString);
                await connection.OpenAsync(ct);
                SqlServerObjectsInstaller.Install(connection, HangfireSchema, enableHeavyMigrations: true);

                // Hangfire keeps a single row with its installed schema version.
                await using var command = new SqlCommand($"SELECT MAX([Version]) FROM [{HangfireSchema}].[Schema];", connection);
                hangfireVersion = await command.ExecuteScalarAsync(ct) is int version ? version : null;
            }, ct);
            hangfire = HangfireSchema;
        }

        ct.ThrowIfCancellationRequested();
        UpgradeEngine grants = null!;
        Step("(grants)", () => grants = Builder(connectionString, options.GrantScriptPrefix)
            .JournalTo(new NullJournal())
            .Build());
        Upgrade(grants, options.GrantScriptPrefix, script => script is null ? "(grants)" : $"(grants:{script})", []);

        return new MigrationReport(applied, discovered - applied.Count, hangfire, hangfireVersion, Stopwatch.GetElapsedTime(started));
    }

    public async Task<IReadOnlyList<ScriptStatus>> StatusAsync(string connectionString, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        connectionString = WithoutPoolBlocking(connectionString);

        var applied = new Dictionary<string, DateTime>(StringComparer.Ordinal);
        await using (var connection = new SqlConnection(connectionString))
        {
            await connection.OpenAsync(ct);
            await using var command = new SqlCommand(
                $"""
                IF OBJECT_ID(N'{JournalSchema}.{JournalTable}', N'U') IS NOT NULL
                    SELECT ScriptName, Applied FROM {JournalSchema}.{JournalTable};
                """,
                connection);
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                applied[reader.GetString(0)] = DateTime.SpecifyKind(reader.GetDateTime(1), DateTimeKind.Utc);
            }
        }

        return options.ScriptAssembly.GetManifestResourceNames()
            .Where(name => IsScript(name, options.AgentScriptPrefix))
            .Order(StringComparer.Ordinal)
            .Select(name => new ScriptStatus(
                ShortName(name, options.AgentScriptPrefix),
                applied.TryGetValue(name, out var at) ? at : null))
            .ToList();
    }

    // After a failed login (database not created yet, wrong password) SqlClient blocks the pool and replays the
    // cached error for up to a minute; migrate must see the database it has just created.
    private static string WithoutPoolBlocking(string connectionString) =>
        new SqlConnectionStringBuilder(connectionString) { PoolBlockingPeriod = PoolBlockingPeriod.NeverBlock }.ConnectionString;

    /// <summary>
    /// Opens a connection that holds the migration lock until it is disposed. Not pooled: closing a pooled
    /// connection keeps its session, and with it the lock, alive on the server.
    /// </summary>
    private async Task<SqlConnection> LockAsync(string connectionString, string connectStep, CancellationToken ct)
    {
        var connection = new SqlConnection(new SqlConnectionStringBuilder(connectionString) { Pooling = false }.ConnectionString);
        try
        {
            await StepAsync(connectStep, () => connection.OpenAsync(ct), ct);
            await StepAsync("(lock)", async () =>
            {
                await using var command = new SqlCommand("sys.sp_getapplock", connection)
                {
                    CommandType = CommandType.StoredProcedure,
                    CommandTimeout = (int)options.LockTimeout.TotalSeconds + 30, // the procedure itself ends the wait
                };
                command.Parameters.AddWithValue("@Resource", LockResource);
                command.Parameters.AddWithValue("@LockMode", "Exclusive");
                command.Parameters.AddWithValue("@LockOwner", "Session");
                command.Parameters.AddWithValue("@LockTimeout", (int)options.LockTimeout.TotalMilliseconds);
                var result = command.Parameters.Add("@Result", SqlDbType.Int);
                result.Direction = ParameterDirection.ReturnValue;
                await command.ExecuteNonQueryAsync(ct);

                // 0 and 1: granted; -1: timeout; other negative values: cancelled, deadlock victim, wrong call.
                switch ((int)result.Value)
                {
                    case >= 0:
                        return;
                    case -1:
                        throw new TimeoutException(string.Create(
                            CultureInfo.InvariantCulture,
                            $"Another migration is still running: no lock within {options.LockTimeout.TotalSeconds} s."));
                    case var code:
                        throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture, $"sp_getapplock returned {code}."));
                }
            }, ct);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private UpgradeEngineBuilder Builder(string connectionString, string prefix) =>
        DeployChanges.To.SqlDatabase(connectionString)
            .WithScriptsEmbeddedInAssembly(options.ScriptAssembly, name => IsScript(name, prefix))
            .WithTransactionPerScript()
            .WithExecutionTimeout(options.CommandTimeout)
            .WithVariablesDisabled()
            // DbUp's own loggers can print connection details: none of its output reaches the console.
            .ResetConfiguredLoggers()
            .LogTo(SilentLog.Instance);

    /// <summary>Runs the engine's pending scripts and adds the applied ones to <paramref name="applied"/>, also when a later one fails.</summary>
    private static void Upgrade(UpgradeEngine engine, string prefix, Func<string?, string> failureName, List<string> applied)
    {
        var result = engine.PerformUpgrade();
        applied.AddRange(result.Scripts.Select(s => ShortName(s.Name, prefix)));
        if (!result.Successful)
        {
            var script = result.ErrorScript is null ? null : ShortName(result.ErrorScript.Name, prefix);
            throw new MigrationFailedException(failureName(script), SqlErrorNumber(result.Error), result.Error);
        }
    }

    private static void Step(string name, Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new MigrationFailedException(name, SqlErrorNumber(ex), ex);
        }
    }

    private static async Task StepAsync(string name, Func<Task> action, CancellationToken ct)
    {
        try
        {
            await action();
        }
        catch (SqlException ex) when (ct.IsCancellationRequested && ex.Number == 0)
        {
            // SqlClient reports a command cancelled through its token as a SQL error without a number.
            throw new OperationCanceledException(ex.Message, ex, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            throw new MigrationFailedException(name, SqlErrorNumber(ex), ex);
        }
    }

    private static int SqlErrorNumber(Exception ex)
    {
        for (Exception? e = ex; e is not null; e = e.InnerException)
        {
            if (e is SqlException sql)
            {
                return sql.Number;
            }
        }

        return 0;
    }

    private static bool IsScript(string resourceName, string prefix) =>
        resourceName.StartsWith(prefix, StringComparison.Ordinal)
        && resourceName.EndsWith(".sql", StringComparison.OrdinalIgnoreCase);

    private static string ShortName(string resourceName, string prefix) =>
        resourceName.StartsWith(prefix, StringComparison.Ordinal) ? resourceName[prefix.Length..] : resourceName;

    /// <summary>DbUp's SQL Server journal, but <c>Applied</c> is the server's UTC clock rather than the runner's local time.</summary>
    private sealed class UtcSqlTableJournal(Func<IConnectionManager> connections, Func<IUpgradeLog> log, string schema, string table)
        : SqlTableJournal(connections, log, schema, table)
    {
        protected override string GetInsertJournalEntrySql(string scriptName, string applied) =>
            $"insert into {FqSchemaTableName} (ScriptName, Applied) values ({scriptName}, SYSUTCDATETIME())";
    }

    private sealed class SilentLog : IUpgradeLog
    {
        public static readonly SilentLog Instance = new();

        public void LogTrace(string format, params object[] args)
        {
        }

        public void LogDebug(string format, params object[] args)
        {
        }

        public void LogInformation(string format, params object[] args)
        {
        }

        public void LogWarning(string format, params object[] args)
        {
        }

        public void LogError(string format, params object[] args)
        {
        }

        public void LogError(Exception ex, string format, params object[] args)
        {
        }
    }
}
