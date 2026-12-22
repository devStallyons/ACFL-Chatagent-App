using System.Data;
using System.Text.Json;
using Colorfly.Agent.Core.Admin;
using Colorfly.Agent.Infrastructure.Runs;
using Hangfire.Storage;
using Microsoft.Data.SqlClient;

namespace Colorfly.Agent.Infrastructure.Admin;

/// <summary>
/// The jobs in the schema <c>hangfire</c> of the agent database, read in place of the Hangfire dashboard, which is not
/// mapped anywhere (BR-ADM-E14-01, CON-027). The queue is not a column, so the newest jobs are read and filtered here.
/// </summary>
internal sealed class HangfireJobMonitor(AgentDatabase database) : IJobMonitor
{
    /// <summary>Jobs looked at per call; Hangfire expires finished jobs after a day, so this is far more than there are.</summary>
    internal const int MaxJobs = 10_000;

    public Task<AdminPage<JobInfo>> ListAsync(string? queue, string? state, int page, int pageSize, CancellationToken ct) =>
        database.UseWithoutTenantAsync(
            async connection =>
            {
                await using var command = new SqlCommand(
                    $"""
                    SELECT TOP ({MaxJobs}) j.Id, j.StateName, j.CreatedAt, j.InvocationData, s.CreatedAt, s.Data
                    FROM [hangfire].[Job] j
                    LEFT JOIN [hangfire].[State] s ON s.Id = j.StateId AND s.JobId = j.Id
                    WHERE @state IS NULL OR j.StateName = @state
                    ORDER BY j.Id DESC;
                    """,
                    connection);
                command.Parameters.Add("@state", SqlDbType.NVarChar, 20).Value = (object?)state ?? DBNull.Value;
                await using var reader = await command.ExecuteReaderAsync(ct);
                var jobs = new List<JobInfo>();
                while (await reader.ReadAsync(ct))
                {
                    var (name, invocationQueue) = Describe(reader.IsDBNull(3) ? null : reader.GetString(3));
                    var jobQueue = invocationQueue ?? QueueOfState(reader.IsDBNull(5) ? null : reader.GetString(5)) ?? "default";
                    if (queue is not null && !string.Equals(jobQueue, queue, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    var stateName = reader.IsDBNull(1) ? "Unknown" : reader.GetString(1);
                    jobs.Add(new JobInfo(
                        reader.GetInt64(0).ToString(System.Globalization.CultureInfo.InvariantCulture),
                        jobQueue,
                        name,
                        stateName,
                        Utc(reader.GetDateTime(2)),
                        reader.IsDBNull(4) ? null : Utc(reader.GetDateTime(4)))
                    {
                        Error = stateName == "Failed" ? KnownError(reader.IsDBNull(5) ? null : reader.GetString(5)) : null,
                    });
                }

                return AdminPaging.Of(jobs, page, pageSize);
            },
            ct);

    private static DateTimeOffset Utc(DateTime value) => new(DateTime.SpecifyKind(value, DateTimeKind.Utc));

    /// <summary>Type and method, and the queue the job was created for; never the arguments.</summary>
    private static (string Name, string? Queue) Describe(string? payload)
    {
        if (payload is null)
        {
            return ("unknown", null);
        }

        try
        {
            var invocation = InvocationData.DeserializePayload(payload);
            var type = invocation.Type?.Split(',')[0] ?? "unknown";
            return ($"{type[(type.LastIndexOf('.') + 1)..]}.{invocation.Method}", string.IsNullOrEmpty(invocation.Queue) ? null : invocation.Queue);
        }
        catch (Exception ex) when (ex is JsonException or FormatException or ArgumentException or InvalidOperationException or Newtonsoft.Json.JsonException)
        {
            return ("unknown", null);
        }
    }

    /// <summary>The message of the state Failed, only when the job ended with an <see cref="AdminJobException"/>.</summary>
    private static string? KnownError(string? data)
    {
        if (data is null)
        {
            return null;
        }

        try
        {
            using var json = JsonDocument.Parse(data);
            var root = json.RootElement;
            return root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("ExceptionType", out var type) && type.ValueKind == JsonValueKind.String
                && type.GetString() == typeof(AdminJobException).FullName
                && root.TryGetProperty("ExceptionMessage", out var message) && message.ValueKind == JsonValueKind.String
                    ? message.GetString()
                    : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The state Enqueued names the queue in its data.</summary>
    private static string? QueueOfState(string? data)
    {
        if (data is null)
        {
            return null;
        }

        try
        {
            using var json = JsonDocument.Parse(data);
            return json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty("Queue", out var value)
                && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
