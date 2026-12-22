using System.Data;
using System.Globalization;
using Colorfly.Agent.Core.Tenancy;
using Microsoft.Data.SqlClient;

namespace Colorfly.Agent.Infrastructure.Tenancy;

/// <summary>
/// Runs the checks of one connection test one after the other and collects their results. Every check has 5 s; when the
/// budget of the whole test is used up or the connection is lost, the remaining checks are skipped.
/// </summary>
/// <param name="time">Clock for the durations.</param>
/// <param name="budget">Cancelled at the end of the budget of the whole test.</param>
/// <param name="ct">Cancelled by the caller.</param>
internal sealed class ConnectionTestRun(TimeProvider time, CancellationToken budget, CancellationToken ct) : IAsyncDisposable
{
    private readonly List<ConnectionCheck> checks = [];
    private readonly long started = time.GetTimestamp();
    private SqlConnection? connection;
    private string? skipReason;
    private CancellationToken current;

    public static TimeSpan CheckTimeout { get; } = TimeSpan.FromSeconds(5);

    /// <summary>Check 1. Without a connection all other checks are skipped.</summary>
    /// <param name="connectionString">Gives the connection string, or null when the password cannot be decrypted.</param>
    public async Task ConnectAsync(Func<string?> connectionString)
    {
        await CheckAsync("connect", async () =>
        {
            if (connectionString() is not { } value)
            {
                return (ConnectionCheckStatus.Fail, TenantDbUnavailableException.CodeOf(TenantDbFailure.CredentialDecryptFailed));
            }

            var candidate = new SqlConnection(value);

            // SqlClient does not always react to the token (name lookup, TLS handshake), so the wait for it is limited too.
            var token = current;
            var opening = Task.Run(() => candidate.OpenAsync(token), CancellationToken.None);
            try
            {
                await opening.WaitAsync(token);
                connection = candidate;
                return (ConnectionCheckStatus.Pass, "");
            }
            catch (Exception ex)
            {
                _ = DisposeAfterAsync(opening, candidate);
                ct.ThrowIfCancellationRequested();
                var (failure, number) = SqlFailure.OfOpen(ex);
                return (ConnectionCheckStatus.Fail, Describe(failure, number));
            }
        });
        if (connection is null)
        {
            skipReason ??= "no connection";
        }
    }

    public async Task CheckAsync(string name, Func<Task<(ConnectionCheckStatus Status, string Detail)>> check)
    {
        ct.ThrowIfCancellationRequested();
        if (budget.IsCancellationRequested)
        {
            skipReason ??= "timeout";
        }

        if (skipReason is not null)
        {
            checks.Add(new(name, ConnectionCheckStatus.Skipped, skipReason, 0));
            return;
        }

        var start = time.GetTimestamp();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(budget, ct);
        limit.CancelAfter(CheckTimeout);
        current = limit.Token;
        (ConnectionCheckStatus Status, string Detail) result;
        try
        {
            result = await check();
        }
        catch (Exception ex) when (ex is OperationCanceledException or SqlException && limit.IsCancellationRequested)
        {
            // SqlClient also reports a cancelled command as a SQL error.
            ct.ThrowIfCancellationRequested();
            result = (ConnectionCheckStatus.Fail, "timeout");
        }
        catch (SqlException ex)
        {
            // Only the number: the text can name the server or the login.
            result = (ConnectionCheckStatus.Fail, string.Create(CultureInfo.InvariantCulture, $"SQL error {ex.Number}"));
        }

        checks.Add(new(name, result.Status, result.Detail, (long)time.GetElapsedTime(start).TotalMilliseconds));
        if (connection is not null && connection.State != ConnectionState.Open)
        {
            skipReason ??= "connection lost";
        }
    }

    public async Task<object?> ScalarAsync(string sql) => (await RowsAsync(sql)) is [[var value, ..], ..] ? value : null;

    /// <summary>All rows of a statement; NULL is null.</summary>
    public async Task<List<object?[]>> RowsAsync(string sql)
    {
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = (int)CheckTimeout.TotalSeconds };
        await using var reader = await command.ExecuteReaderAsync(current);
        var rows = new List<object?[]>();
        while (await reader.ReadAsync(current))
        {
            var row = new object?[reader.FieldCount];
            for (var i = 0; i < row.Length; i++)
            {
                row[i] = reader.IsDBNull(i) ? null : reader.GetValue(i);
            }

            rows.Add(row);
        }

        return rows;
    }

    public ConnectionTestReport Report(string? version, string? edition)
    {
        // A skipped check proves nothing, so the test has failed.
        var overall = checks.Any(c => c.Status is ConnectionCheckStatus.Fail or ConnectionCheckStatus.Skipped) ? ConnectionCheckStatus.Fail
            : checks.Any(c => c.Status == ConnectionCheckStatus.Warn) ? ConnectionCheckStatus.Warn
            : ConnectionCheckStatus.Pass;
        return new(overall, checks, version, edition, (long)time.GetElapsedTime(started).TotalMilliseconds);
    }

    public async ValueTask DisposeAsync()
    {
        if (connection is not null)
        {
            await connection.DisposeAsync();
        }
    }

    private static async Task DisposeAfterAsync(Task opening, SqlConnection connection)
    {
        await opening.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await connection.DisposeAsync();
    }

    private static string Describe(TenantDbFailure failure, int number)
    {
        var text = failure switch
        {
            TenantDbFailure.LoginFailed => "login failed",
            TenantDbFailure.DbUnavailable => "the database does not exist or the login has no access to it",
            TenantDbFailure.TlsFailed => "the server certificate is not trusted, has another name, or encryption was refused",
            _ => "server not found or not reachable",
        };
        return string.Create(
            CultureInfo.InvariantCulture, $"{TenantDbUnavailableException.CodeOf(failure)}: {(number == 0 ? "" : $"{number} ")}{text}");
    }
}
