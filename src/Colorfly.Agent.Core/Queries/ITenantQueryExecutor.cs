using System.Data;
using Colorfly.Agent.Core.Results;
using Colorfly.Agent.Core.Runs;
using Colorfly.Agent.Core.Tenancy;

namespace Colorfly.Agent.Core.Queries;

/// <summary>
/// The only way to run a query on a tenant database (BR-SQL-E07-01): read-only login, row cap, timeout, cancellation, no
/// transaction. Callers add the row scope themselves before they come here.
/// </summary>
/// <remarks>
/// All methods throw <see cref="TenantDbUnavailableException"/> when the database cannot be reached, and
/// <see cref="QueryFailedException"/> when it refuses or aborts the query.
/// </remarks>
public interface ITenantQueryExecutor
{
    /// <summary>Runs a query and stores its rows, at most the cap of the purpose.</summary>
    Task<StoredResult> ExecuteAsync(QueryRequest request, IRowShaper shaper, CancellationToken ct);

    /// <summary>Runs a small lookup whose rows are used at once and not stored, at most 20 rows and 5 s.</summary>
    Task<IReadOnlyList<object?[]>> LookupAsync(QueryRequest request, CancellationToken ct);

    /// <summary>Asks the database for the columns of a statement without running it (FR-SQL-005, FR-CAT-009).</summary>
    Task<DescribeResult> DescribeAsync(TenantContext tenant, string sql, CancellationToken ct);
}

/// <param name="Run">The run, with tenant and user.</param>
/// <param name="Tier">1-3; null for a lookup.</param>
/// <param name="Purpose">Decides cap and timeout.</param>
/// <param name="CommandText">T-SQL made by code or accepted by the guard. Values only as parameters (BR-CAT-E06-04).</param>
/// <param name="Parameters">In the order of the text.</param>
public sealed record QueryRequest(
    RunContext Run, int? Tier, QueryPurpose Purpose, string CommandText, IReadOnlyList<QueryParameter> Parameters)
{
    /// <summary>Report id for the execution log; null logs the SQL text.</summary>
    public string? ReportId { get; init; }

    /// <summary>Lower cap than that of the purpose, for a limit of the user. A result cut at it is not "truncated".</summary>
    public int? Limit { get; init; }

    /// <summary>What the guard found and how often the model has tried; for Tier 3 only.</summary>
    public Tier3Attempt? Attempt { get; init; }

    /// <summary>
    /// A longer time limit for a lookup of our own code that reads a whole view, such as the check of the newest day of a
    /// dataset. At most that of a chat query; null keeps that of the purpose.
    /// </summary>
    public TimeSpan? Timeout { get; init; }
}

/// <param name="Number">From 1.</param>
/// <param name="RawSql">What the model wrote.</param>
/// <param name="GuardResultJson">Violations and metrics of the guard.</param>
/// <param name="DryRunResultJson">Result of the dry run.</param>
public sealed record Tier3Attempt(int Number, string RawSql, string GuardResultJson, string? DryRunResultJson);

public enum QueryPurpose
{
    Chat,
    Export,
    Schedule,
    Lookup,
    Validate,
}

/// <summary>A typed value. Size, precision and scale come from the catalogue, never from the value.</summary>
/// <param name="Name">With <c>@</c>.</param>
/// <param name="Type">SQL type.</param>
/// <param name="Value">Null becomes SQL NULL.</param>
public sealed record QueryParameter(string Name, SqlDbType Type, object? Value)
{
    /// <summary>For text; -1 for max.</summary>
    public int? Size { get; init; }

    public byte? Precision { get; init; }

    public byte? Scale { get; init; }

    /// <summary>True for personal data and for the scope: the execution log gets a placeholder.</summary>
    public bool Sensitive { get; init; }
}

/// <summary>Turns database rows into result rows: labels, hidden flag columns, zero base (BR-CAT-E06-16).</summary>
public interface IRowShaper
{
    /// <summary>Called once before the first row.</summary>
    /// <returns>The columns to store.</returns>
    /// <exception cref="QueryFailedException">The columns are not the declared ones (catalogue drift).</exception>
    IReadOnlyList<ResultColumn> Start(IReadOnlyList<DatabaseColumn> columns);

    /// <summary>Called for every row in order.</summary>
    object?[] Shape(object?[] row);
}

/// <param name="Name">Name in the result; empty when the query gave none.</param>
/// <param name="SqlType">For example <c>nvarchar(40)</c> or <c>decimal(18,2)</c>.</param>
public sealed record DatabaseColumn(string Name, string SqlType);

/// <param name="Columns">The columns, when there is no error.</param>
/// <param name="ErrorNumber">SQL error number, or null.</param>
/// <param name="ErrorMessage">Without server, database and login names, at most 300 characters.</param>
public sealed record DescribeResult(IReadOnlyList<DatabaseColumn> Columns, int? ErrorNumber, string? ErrorMessage);

public enum QueryFailure
{
    /// <summary>Longer than the time limit.</summary>
    Timeout,

    /// <summary>The estimated cost is above the limit of Tier 3 (error 8649).</summary>
    CostLimit,

    /// <summary>The login may not read an object.</summary>
    PermissionDenied,

    /// <summary>The database does not have what the catalogue declares.</summary>
    Drift,

    /// <summary>Every other SQL error.</summary>
    Sql,
}

/// <param name="failure">What went wrong.</param>
/// <param name="message">Safe for the model: no server, database or login name and no data, at most 300 characters.</param>
/// <param name="sqlError">SQL error number, when there is one.</param>
public sealed class QueryFailedException(QueryFailure failure, string message, int? sqlError = null) : Exception(message)
{
    public QueryFailure Failure { get; } = failure;

    public int? SqlError { get; } = sqlError;
}
