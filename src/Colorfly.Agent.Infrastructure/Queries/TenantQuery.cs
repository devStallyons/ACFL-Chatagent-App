using System.Data;
using System.Data.Common;
using System.Data.SqlTypes;
using System.Globalization;
using Colorfly.Agent.Core.Queries;
using Colorfly.Agent.Core.Tenancy;
using Microsoft.Data.SqlClient;

namespace Colorfly.Agent.Infrastructure.Queries;

/// <summary>
/// One running command on a tenant database. It stops when the caller cancels or the time limit is reached, and it gives
/// the connection back within 2 s even when the server does not answer (NFR-PERF-007). Errors come out as
/// <see cref="QueryFailedException"/>, <see cref="TenantDbUnavailableException"/> or cancellation.
/// </summary>
internal sealed class TenantQuery : IAsyncDisposable
{
    /// <summary>Longer cells are cut, so that one query cannot fill the memory. Excel takes no longer ones either.</summary>
    private const int MaxCellCharacters = 32_000;

    /// <summary>How long the driver may take to stop before the wait for it ends.</summary>
    private static readonly TimeSpan StopTime = TimeSpan.FromMilliseconds(1_500);

    private readonly TenantConnectionLease lease;
    private readonly SqlCommand command;
    private readonly CancellationToken caller;
    private readonly CancellationTokenSource stop;
    private readonly CancellationTokenSource giveUp = new();
    private readonly CancellationTokenRegistration onStop;
    private SqlDataReader? reader;
    private Task running = Task.CompletedTask;
    private bool[] longText = [];
    private bool ended;
    private int disposed;

    private TenantQuery(TenantConnectionLease lease, string text, IReadOnlyList<QueryParameter> parameters, TimeSpan timeout, CancellationToken caller)
    {
        this.lease = lease;
        this.caller = caller;
        // Values are always parameters. The text comes from the catalogue, the compiler or the guard.
#pragma warning disable CA2100
        command = new SqlCommand(text, (SqlConnection)lease.Connection) { CommandTimeout = (int)timeout.TotalSeconds };
#pragma warning restore CA2100
        foreach (var parameter in parameters)
        {
            command.Parameters.Add(ToSql(parameter));
        }

        stop = CancellationTokenSource.CreateLinkedTokenSource(caller);
        stop.CancelAfter(timeout + TimeSpan.FromSeconds(1)); // watchdog: the timeout of the driver counts each read alone
        onStop = stop.Token.Register(() => giveUp.CancelAfter(StopTime));
    }

    /// <summary>Columns of the first result.</summary>
    public IReadOnlyList<DatabaseColumn> Columns { get; private set; } = [];

    public SqlConnection Connection => command.Connection;

    /// <param name="lease">The query owns it from now on.</param>
    /// <param name="text">The batch.</param>
    /// <param name="parameters">Its values.</param>
    /// <param name="costLimit">Estimated seconds the server allows; 0 is no limit. Always set, because connections are pooled (BR-SQL-E07-09).</param>
    /// <param name="timeout">For the whole query.</param>
    /// <param name="ct">Stops the query.</param>
    public static async Task<TenantQuery> StartAsync(
        TenantConnectionLease lease, string text, IReadOnlyList<QueryParameter> parameters, int costLimit, TimeSpan timeout, CancellationToken ct)
    {
        var batch = string.Create(CultureInfo.InvariantCulture, $"SET QUERY_GOVERNOR_COST_LIMIT {costLimit};\n{text}");
        var query = new TenantQuery(lease, batch, parameters, timeout, ct);
        try
        {
            query.reader = await query.RunAsync(token => query.command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, token));
            var schema = query.reader.FieldCount > 0 ? await query.RunAsync(token => query.reader.GetColumnSchemaAsync(token)) : [];
            query.Columns = [.. schema.Select(column => new DatabaseColumn(column.ColumnName ?? "", TypeOf(column)))];
            query.longText = [.. schema.Select(column => column.DataType == typeof(string) && column.ColumnSize is null or > MaxCellCharacters)];
            return query;
        }
        catch
        {
            await query.DisposeAsync();
            throw;
        }
    }

    /// <summary>The next row, or null after the last one.</summary>
    public async Task<object?[]?> NextAsync()
    {
        if (ended || !await RunAsync(reader!.ReadAsync))
        {
            ended = true;
            return null;
        }

        try
        {
            var row = new object?[Columns.Count];
            for (var i = 0; i < row.Length; i++)
            {
                row[i] = reader.IsDBNull(i) ? null : longText[i] ? ReadText(i) : ReadValue(i);
            }

            return row;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            throw Translate(ex);
        }
    }

    /// <summary>Stops the command if rows are left, and gives the connection back.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) == 1)
        {
            return;
        }

        var closing = Task.Run(async () =>
        {
            await running.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            try
            {
                if (reader is not null)
                {
                    if (!ended)
                    {
                        command.Cancel(); // else the driver reads all remaining rows
                    }

                    await reader.DisposeAsync();
                }
            }
            catch (Exception ex) when (ex is SqlException or InvalidOperationException or IOException)
            {
                // The answer to the cancellation; the connection goes back to the pool or is dropped.
            }
            finally
            {
                await command.DisposeAsync();
                await lease.DisposeAsync();
            }
        });
        await onStop.DisposeAsync();
        await Task.WhenAny(closing, Task.Delay(StopTime, CancellationToken.None)); // later it goes on in the background
        stop.Dispose();
        giveUp.Dispose();
    }

    /// <summary>One call of the driver, which must not outlive the limits even if the driver hangs.</summary>
    private async Task<T> RunAsync<T>(Func<CancellationToken, Task<T>> call)
    {
        try
        {
            stop.Token.ThrowIfCancellationRequested();
            var task = call(stop.Token);
            if (!task.IsCompletedSuccessfully)
            {
                running = task;
                await task.WaitAsync(giveUp.Token);
            }

            return await task;
        }
        catch (Exception ex)
        {
            throw Translate(ex);
        }
    }

    private Exception Translate(Exception exception)
    {
        if (caller.IsCancellationRequested)
        {
            return new OperationCanceledException(caller);
        }

        if (stop.IsCancellationRequested)
        {
            return QueryErrors.Failure(QueryFailure.Timeout, null);
        }

        if (lease.ReportCommandFailure(exception) is { } unavailable)
        {
            return unavailable;
        }

        return exception switch
        {
            SqlException { Number: 229 or 230 or 262 or 297 } ex => new PermissionDeniedException(QueryErrors.ToFailure(ex), QueryErrors.DeniedObject(ex.Message)),
            SqlException ex => QueryErrors.ToFailure(ex),
            _ => QueryErrors.Failure(QueryFailure.Sql, null), // a value that .NET cannot hold
        };
    }

    private object ReadValue(int i) => reader!.GetDataTypeName(i) is "decimal" or "numeric" ? ReadDecimal(i) : reader.GetValue(i);

    private string ReadText(int i)
    {
        var buffer = new char[MaxCellCharacters];
        using var text = reader!.GetTextReader(i);
        var length = text.ReadBlock(buffer, 0, buffer.Length);
        return new string(buffer, 0, length);
    }

    /// <summary>SQL Server has up to 38 digits and .NET 28: digits after the point are dropped until the number fits.</summary>
    private decimal ReadDecimal(int i)
    {
        var value = reader!.GetFieldValue<SqlDecimal>(i);
        for (var scale = Math.Min((int)value.Scale, 28); ; scale--)
        {
            try
            {
                return (scale == value.Scale ? value : SqlDecimal.AdjustScale(value, scale - value.Scale, fRound: true)).Value;
            }
            catch (OverflowException) when (scale > 0)
            {
                // try with one digit less
            }
        }
    }

    /// <summary>The type as SQL text, for example <c>decimal(18,2)</c>.</summary>
    private static string TypeOf(DbColumn column) => column.DataTypeName switch
    {
        { } name and ("nvarchar" or "varchar" or "nchar" or "char" or "binary" or "varbinary") =>
            column.ColumnSize is null or > 8_000 ? $"{name}(max)" : string.Create(CultureInfo.InvariantCulture, $"{name}({column.ColumnSize})"),
        { } name and ("decimal" or "numeric") => string.Create(CultureInfo.InvariantCulture, $"{name}({column.NumericPrecision},{column.NumericScale})"),
        { } name and ("datetime2" or "datetimeoffset" or "time") => string.Create(CultureInfo.InvariantCulture, $"{name}({column.NumericScale})"),
        var name => name ?? "",
    };

    private static SqlParameter ToSql(QueryParameter parameter)
    {
        var result = new SqlParameter(parameter.Name, parameter.Type) { Value = parameter.Value ?? DBNull.Value };
        if (parameter.Size is { } size)
        {
            result.Size = size;
        }

        if (parameter.Precision is { } precision)
        {
            result.Precision = precision;
        }

        if (parameter.Scale is { } scale)
        {
            result.Scale = scale;
        }

        return result;
    }
}

/// <summary>Carries the name of the refused object to the audit trail; callers get <see cref="Failure"/>.</summary>
internal sealed class PermissionDeniedException(QueryFailedException failure, string? objectName) : Exception(failure.Message)
{
    public QueryFailedException Failure { get; } = failure;

    public string? ObjectName { get; } = objectName;
}
