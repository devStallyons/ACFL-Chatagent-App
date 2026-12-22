using System.Text.Json.Serialization;
using Colorfly.Agent.Core.Answers;
using Colorfly.Agent.Core.Conversations;
using Colorfly.Agent.Core.Privacy;
using Colorfly.Agent.Core.Runs;
using Colorfly.Agent.Core.Runs.Events;

namespace Colorfly.Agent.Core.Results;

/// <summary>
/// Query results, kept encrypted for some days and only readable for the user who asked (E04 §3.5). The rows can hold
/// personal data: never write them to a log, a trace or an exception. Every method throws
/// <see cref="RunStoreException"/> when the database or the encryption keys cannot be used.
/// </summary>
public interface IResultStore
{
    /// <summary>Highest number of sample rows the model may see (FR-SEC-006).</summary>
    const int MaxSampleRows = 20;

    /// <summary>Highest number of rows in one page.</summary>
    const int MaxPageSize = 500;

    /// <summary>
    /// Stores a result. Rows are read until <paramref name="maxRows"/> are stored; when there is one more, or the size
    /// limit is reached, the result is marked as truncated.
    /// </summary>
    /// <param name="run">The run that asked.</param>
    /// <param name="columns">1-100 columns with different names.</param>
    /// <param name="rows">
    /// One value per column: null or <see cref="DBNull"/>, text, any number, <see cref="bool"/>, <see cref="DateOnly"/>,
    /// <see cref="DateTime"/> (UTC) or <see cref="Guid"/>. See <see cref="ResultColumn"/> for what is kept.
    /// </param>
    /// <param name="maxRows">Row cap of the query.</param>
    /// <param name="ct">Cancels the call; nothing is stored then.</param>
    /// <exception cref="NotFoundException">The run is not one of the caller.</exception>
    /// <exception cref="ArgumentException">A row does not fit the columns. The message names the column, never the value.</exception>
    Task<StoredResult> SaveAsync(
        RunContext run, IReadOnlyList<ResultColumn> columns, IAsyncEnumerable<object?[]> rows, int maxRows, CancellationToken ct);

    /// <summary>Some rows of a result, for display. Personal data is not masked: see <see cref="ResultColumn"/>.</summary>
    /// <param name="caller">Owner of the result.</param>
    /// <param name="handle">The handle.</param>
    /// <param name="offset">Index of the first row, from 0.</param>
    /// <param name="size">1 to <see cref="MaxPageSize"/>.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <exception cref="NotFoundException">Unknown, expired or not one of the caller.</exception>
    Task<ResultPage> GetPageAsync(TenantUserContext caller, string handle, int offset, int size, CancellationToken ct);

    /// <summary>All rows of a result, one after the other, for files and calculations. Not masked either.</summary>
    /// <exception cref="NotFoundException">Unknown, expired or not one of the caller.</exception>
    Task<ResultReader> OpenReaderAsync(TenantUserContext caller, string handle, CancellationToken ct);

    /// <summary>What the model may see of a result.</summary>
    /// <param name="caller">Owner of the result.</param>
    /// <param name="handle">The handle.</param>
    /// <param name="sampleRows">0 to <see cref="MaxSampleRows"/>; the setting <c>Results:SampleRowsForModel</c> can lower it.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <exception cref="NotFoundException">Unknown, expired or not one of the caller.</exception>
    Task<ModelResultView> GetModelViewAsync(TenantUserContext caller, string handle, int sampleRows, CancellationToken ct);

    /// <summary>
    /// Keeps what the rows alone do not say: the query, its labels, units and empty cells. A file that is asked for in a
    /// later run needs it (E09).
    /// </summary>
    Task SaveAnswerAsync(TenantUserContext caller, DataAnswer answer, CancellationToken ct);

    /// <summary>The answer without sample rows; null for a result nobody has kept one for.</summary>
    /// <exception cref="NotFoundException">Unknown, expired or not one of the caller.</exception>
    Task<DataAnswer?> GetAnswerAsync(TenantUserContext caller, string handle, CancellationToken ct);
}

/// <summary>
/// A column of a result. Its type decides what the values are when they are read again: <see cref="string"/> for text and
/// month (<c>yyyy-MM</c>), <see cref="long"/>, <see cref="decimal"/>, <see cref="bool"/>, <see cref="DateOnly"/> or
/// <see cref="DateTime"/> in UTC.
/// </summary>
/// <param name="Name">Column name in the query.</param>
/// <param name="Label">Header text.</param>
/// <param name="Type">Type of the values.</param>
/// <param name="Unit">For example <c>INR</c>, <c>units</c> or <c>%</c>.</param>
/// <param name="Pii">
/// True for personal data. The model sees only tokens of its values (E15 FR-SEC-004), and display masks them unless the
/// role policy unmasks them (FR-SEC-005).
/// </param>
public sealed record ResultColumn(string Name, string Label, ColumnType Type, string? Unit, bool Pii)
{
    /// <summary>The kind of personal data; null when it is not known, which counts as <see cref="PiiKind.Other"/>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PiiKind? PiiKind { get; init; }

    /// <summary>The kind that tokens and masks use; null for a column without personal data.</summary>
    [JsonIgnore]
    public PiiKind? Kind => Pii ? PiiKind ?? Privacy.PiiKind.Other : null;

    /// <summary>True for text from the tenant database: it could try to give the model instructions (BR-CONV-E04-17).</summary>
    public bool Untrusted => Type == ColumnType.Text;
}

public sealed record StoredResult(string Handle, ModelResultView ModelView);

/// <summary>Content of the tool result (E04 §5.5), and all the model may see of a result.</summary>
/// <param name="ResultHandle">The handle.</param>
/// <param name="Columns">All columns.</param>
/// <param name="RowCount">Stored rows.</param>
/// <param name="Truncated">True when the query had more rows.</param>
/// <param name="Aggregates">Over all stored rows, by column name.</param>
/// <param name="SampleRows">
/// The first rows. Values of columns with personal data are tokens of the thread (E15 FR-SEC-004), or
/// <see cref="MaskedValue"/> where no token could be given.
/// </param>
public sealed record ModelResultView(
    string ResultHandle,
    IReadOnlyList<ResultColumn> Columns,
    int RowCount,
    bool Truncated,
    IReadOnlyDictionary<string, ColumnAggregates> Aggregates,
    IReadOnlyList<object?[]> SampleRows)
{
    public const string MaskedValue = "[masked]";
}

/// <param name="Count">Values that are not null.</param>
/// <param name="Nulls">Null values.</param>
public sealed record ColumnAggregates(int Count, int Nulls)
{
    // Numbers only, and never for personal data. Null without values; sum and average also when they are too large.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? Sum { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? Min { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? Max { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? Avg { get; init; }

    /// <summary>Numbers only: values that are 0, when there are any. Rows of 0 are rows without sales, not rows with sales.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Zeros { get; init; }

    /// <summary>Text only: number of different values, counted up to 1,000.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Distinct { get; init; }
}

/// <param name="Columns">All columns.</param>
/// <param name="Rows">The rows of the page; empty behind the last one.</param>
/// <param name="TotalRows">Stored rows.</param>
/// <param name="Truncated">True when the query had more rows.</param>
public sealed record ResultPage(IReadOnlyList<ResultColumn> Columns, IReadOnlyList<object?[]> Rows, int TotalRows, bool Truncated);

/// <param name="Columns">All columns.</param>
/// <param name="TotalRows">Stored rows.</param>
/// <param name="Truncated">True when the query had more rows.</param>
/// <param name="Rows">
/// Read in pieces while it is enumerated. Throws <see cref="NotFoundException"/> when the result expires meanwhile.
/// </param>
public sealed record ResultReader(IReadOnlyList<ResultColumn> Columns, int TotalRows, bool Truncated, IAsyncEnumerable<object?[]> Rows);
