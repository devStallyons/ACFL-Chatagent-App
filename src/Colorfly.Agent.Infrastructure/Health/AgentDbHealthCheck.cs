using System.Globalization;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Colorfly.Agent.Infrastructure.Health;

/// <summary>Readiness check: <c>SELECT 1</c> on the agent DB as the runtime login, within 2 s (E01 §5.1).</summary>
public sealed class AgentDbHealthCheck : IHealthCheck
{
    public const string Name = "agentDb";

    private const string NotUsable = "ConnectionStrings:AgentDb is missing or not a valid connection string.";

    private readonly string? connectionString;

    public AgentDbHealthCheck(string connectionString)
    {
        try
        {
            var builder = new SqlConnectionStringBuilder(connectionString)
            {
                ConnectTimeout = (int)Timeout.TotalSeconds,
                CommandTimeout = (int)Timeout.TotalSeconds,

                // After a failed login SqlClient answers from a cached error for up to a minute,
                // which would keep the instance out of service after the database is back.
                PoolBlockingPeriod = PoolBlockingPeriod.NeverBlock,
            };
            this.connectionString = builder.DataSource.Length > 0 ? builder.ConnectionString : null;
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or OverflowException)
        {
            // The message can quote a value, or a piece of the password as an unknown keyword: not kept.
        }
    }

    public static TimeSpan Timeout { get; } = TimeSpan.FromSeconds(2);

    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (connectionString is null)
        {
            return new(context.Registration.FailureStatus, NotUsable);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(Timeout);
        try
        {
            // WaitAsync keeps the limit even when SqlClient does not react to the token (name lookup, TLS handshake).
            await Task.Run(() => ProbeAsync(connectionString, timeout.Token), timeout.Token).WaitAsync(timeout.Token);
            return HealthCheckResult.Healthy();
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new(context.Registration.FailureStatus, "No answer within 2 s.");
        }
        catch (SqlException ex)
        {
            return new(context.Registration.FailureStatus, string.Create(CultureInfo.InvariantCulture, $"SQL error {ex.Number}: {ex.Message}"));
        }
        catch (ArgumentException)
        {
            // Settings that exclude each other are only found when the connection is created.
            return new(context.Registration.FailureStatus, NotUsable);
        }
        catch (InvalidOperationException ex)
        {
            // For example: no free connection in the pool.
            return new(context.Registration.FailureStatus, ex.Message);
        }
    }

    private static async Task ProbeAsync(string connectionString, CancellationToken ct)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var command = new SqlCommand("SELECT 1;", connection);
        await command.ExecuteScalarAsync(ct);
    }
}
