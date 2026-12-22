using System.Data;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Colorfly.Agent.Core.Audit;
using Microsoft.Data.SqlClient;

namespace Colorfly.Agent.Infrastructure.Audit;

/// <summary>Writes to the schema <c>audit</c> of the agent database as the runtime login.</summary>
/// <param name="connectionString">Connection string <c>AgentDb</c>; null or empty fails every write.</param>
/// <param name="instanceId">Added to every event as <c>instanceId</c>.</param>
/// <param name="time">Clock of the events.</param>
/// <param name="mode">
/// Tamper evidence (E13 BR-AUD-E13-05): in hash-chain mode every row is linked to the one before it (<see cref="AuditChain"/>);
/// in ledger mode SQL Server keeps the ledger. Auto asks the server once.
/// </param>
internal sealed partial class SqlAuditLog(string? connectionString, string instanceId, TimeProvider time, AuditMode mode = AuditMode.Auto) : IAuditLog
{
    private const string EventColumns = "(audit_id, event_type, tenant_id, actor, run_id, origin_run_id, time_utc, outcome, payload_json)";
    private const string EventValues = "(@id, @type, @tenant, @actor, @run, @origin, @time, @outcome, @payload)";
    private const string InsertEvent = $"INSERT INTO audit.audit_event {EventColumns} VALUES {EventValues};";
    private const string ChainEvent = $"""
        {AuditChain.Begin}
        SELECT TOP (0) * INTO #row FROM {AuditChain.Event};
        INSERT INTO #row {EventColumns} VALUES {EventValues};
        {AuditChain.LinkEvent}
        """;

    // The caller may hold the write lock of the registry meanwhile.
    private const int TimeoutSeconds = 5;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    private readonly string? connectionString = Prepare(connectionString);

    // -1 until the server was asked, then 0 for ledger and 1 for hash chain.
    private int chained = mode switch { AuditMode.Ledger => 0, AuditMode.HashChain => 1, _ => -1 };

    public async Task<string> WriteEventAsync(AuditEvent auditEvent, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(auditEvent);
        RequireLength(auditEvent.Type, 40);
        RequireLength(auditEvent.Actor, 128);
        RequireLength(auditEvent.RunId, 64);
        RequireLength(auditEvent.OriginRunId, 64);
        if (connectionString is null)
        {
            throw new AuditWriteException("ConnectionStrings:AgentDb is missing or not a valid connection string.");
        }

        var now = time.GetUtcNow();
        var id = AuditId.New(now);
        var payload = new Dictionary<string, object?>(auditEvent.Payload) { ["instanceId"] = instanceId };
        try
        {
            await using var connection = new SqlConnection(connectionString);
            await connection.OpenAsync(ct);
            await using var command = new SqlCommand(await IsChainedAsync(connection, ct) ? ChainEvent : InsertEvent, connection);
            command.Parameters.Add("@id", SqlDbType.VarChar, 30).Value = id;
            command.Parameters.Add("@type", SqlDbType.VarChar, 40).Value = auditEvent.Type;
            command.Parameters.Add("@tenant", SqlDbType.UniqueIdentifier).Value = (object?)auditEvent.TenantId ?? DBNull.Value;
            command.Parameters.Add("@actor", SqlDbType.VarChar, 128).Value = auditEvent.Actor;
            command.Parameters.Add("@run", SqlDbType.NVarChar, 64).Value = (object?)auditEvent.RunId ?? DBNull.Value;
            command.Parameters.Add("@origin", SqlDbType.NVarChar, 64).Value = (object?)auditEvent.OriginRunId ?? DBNull.Value;
            command.Parameters.Add(new SqlParameter("@time", SqlDbType.DateTime2) { Scale = 3, Value = now.UtcDateTime });
            command.Parameters.Add("@outcome", SqlDbType.VarChar, 16).Value = auditEvent.Outcome.ToString();
            command.Parameters.Add("@payload", SqlDbType.NVarChar, -1).Value = JsonSerializer.Serialize(payload, Json);
            await command.ExecuteNonQueryAsync(ct);
            return id;
        }
        catch (SqlException) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct); // SqlClient reports a cancelled command as a SQL error
        }
        catch (SqlException ex)
        {
            // Its text can name the server and the login.
            throw new AuditWriteException(string.Create(CultureInfo.InvariantCulture, $"The audit trail is not available: SQL error {ex.Number}."));
        }
        catch (ArgumentException)
        {
            // Settings that exclude each other are only found when the connection is created.
            throw new AuditWriteException("ConnectionStrings:AgentDb is not a valid connection string.");
        }
        catch (InvalidOperationException)
        {
            throw new AuditWriteException("The audit trail is not available: no free connection to the agent database.");
        }
    }

    /// <summary>Whether rows are chained: the setting, or for auto whether the server is older than SQL Server 2022 (16.x).</summary>
    private async Task<bool> IsChainedAsync(SqlConnection connection, CancellationToken ct)
    {
        var known = Volatile.Read(ref chained);
        if (known >= 0)
        {
            return known == 1;
        }

        await using var command = new SqlCommand("SELECT CAST(SERVERPROPERTY('ProductMajorVersion') AS int);", connection);
        var major = await command.ExecuteScalarAsync(ct) is int version ? version : 0;
        Volatile.Write(ref chained, major >= 16 ? 0 : 1);
        return major < 16;
    }

    private static void RequireLength(string? value, int max, [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(value))] string? name = null)
    {
        if (value?.Length > max)
        {
            throw new ArgumentException($"At most {max} characters.", name);
        }
    }

    private static string? Prepare(string? connectionString)
    {
        try
        {
            var builder = new SqlConnectionStringBuilder(connectionString)
            {
                ConnectTimeout = TimeoutSeconds,
                CommandTimeout = TimeoutSeconds,
                PoolBlockingPeriod = PoolBlockingPeriod.NeverBlock, // work again as soon as the database is back
            };
            return builder.DataSource.Length > 0 ? builder.ConnectionString : null;
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or OverflowException)
        {
            return null; // the message can quote a value, so it is not kept
        }
    }
}
