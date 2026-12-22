using System.Data;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using Colorfly.Agent.Core.Answers;
using Colorfly.Agent.Core.Conversations;
using Colorfly.Agent.Core.Privacy;
using Colorfly.Agent.Core.Results;
using Colorfly.Agent.Core.Runs;
using Colorfly.Agent.Core.Runs.Events;
using Colorfly.Agent.Infrastructure.Conversations;
using Colorfly.Agent.Infrastructure.Runs;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using static Colorfly.Agent.Infrastructure.Runs.AgentDatabase;

namespace Colorfly.Agent.Infrastructure.Results;

/// <summary>Stored results in <c>app.result_set</c>, with their rows in compressed and encrypted chunks.</summary>
internal sealed class SqlResultStore(
    AgentDatabase database,
    ResultProtector protector,
    IForeignReferenceLog foreignReferences,
    IPiiTokenizer tokenizer,
    MemoryMetrics metrics,
    IOptions<ResultOptions> options,
    IOptions<RetentionOptions> retention,
    TimeProvider time) : IResultStore
{
    private const int MaxColumns = 100;

    private static readonly JsonSerializerOptions Json = QuerySpecJson.Options;

    private readonly ResultOptions options = options.Value;

    public async Task<StoredResult> SaveAsync(
        RunContext run, IReadOnlyList<ResultColumn> columns, IAsyncEnumerable<object?[]> rows, int maxRows, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(columns);
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxRows);
        if (columns.Count is 0 or > MaxColumns || columns.Select(c => c.Name).Distinct(StringComparer.Ordinal).Count() != columns.Count)
        {
            throw new ArgumentException($"A result needs 1 to {MaxColumns} columns with different names.", nameof(columns));
        }

        // First all rows are read and compressed, then they are stored in one short transaction.
        var tenantId = run.Caller.TenantId;
        var chunks = new List<byte[]>();
        var pending = new List<object?[]>(options.ChunkRows);
        var sample = new List<object?[]>(options.SampleRowsForModel);
        var aggregator = new ResultAggregator(columns);
        var rowCount = 0;
        var byteSize = 0L;
        var truncated = false;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await foreach (var row in rows.WithCancellation(ct))
        {
            if (rowCount + pending.Count == maxRows)
            {
                truncated = true;
                break;
            }

            pending.Add(ResultValues.Normalise(columns, row));
            if (pending.Count == options.ChunkRows && !TryAddChunk())
            {
                truncated = true;
                break;
            }
        }

        if (pending.Count > 0 && !TryAddChunk())
        {
            truncated = true;
        }

        var aggregates = aggregator.Result();
        var handle = ResultHandle.New();
        var now = time.GetUtcNow();
        var sha256 = hash.GetHashAndReset();
        await database.UseAsync(
            run.Caller,
            async connection =>
            {
                await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(ct);
                await using (var command = Command(connection, transaction, run.Caller,
                    """
                    INSERT INTO app.result_set
                        (handle, tenant_id, user_id, thread_id, run_id, columns_json, row_count, truncated, cap, chunk_count, chunk_rows,
                         byte_size, sha256, aggregates_json, scope_fingerprint, created_at, expires_at)
                    SELECT @handle, r.tenant_id, r.user_id, r.thread_id, r.run_id, @columns, @rows, @truncated, @cap, @chunks, @chunkRows,
                           @bytes, @hash, @aggregates, @scope, @now, @expires
                    FROM app.run AS r
                    WHERE r.run_id = @run AND r.thread_id = @thread AND r.tenant_id = @tenant AND r.user_id = @user;
                    """))
                {
                    AddAnsi(command, "@handle", 30, handle);
                    AddText(command, "@run", 64, run.RunId.Value);
                    AddText(command, "@thread", 64, run.ThreadId);
                    AddText(command, "@columns", -1, JsonSerializer.Serialize(columns, Json));
                    AddInt(command, "@rows", rowCount);
                    AddBit(command, "@truncated", truncated);
                    AddInt(command, "@cap", maxRows);
                    AddInt(command, "@chunks", chunks.Count);
                    AddInt(command, "@chunkRows", options.ChunkRows);
                    command.Parameters.Add("@bytes", SqlDbType.BigInt).Value = byteSize;
                    command.Parameters.Add("@hash", SqlDbType.Binary, 32).Value = sha256;
                    AddText(command, "@aggregates", -1, JsonSerializer.Serialize(aggregates, Json));
                    AddAnsi(command, "@scope", 64, run.Scope?.Fingerprint);
                    AddTime(command, "@now", now);
                    AddTime(command, "@expires", now.AddDays(retention.Value.ResultDays));
                    if (await command.ExecuteNonQueryAsync(ct) == 0)
                    {
                        await transaction.RollbackAsync(ct);
                        throw await OwnedRows.NotFoundAsync(connection, run.Caller, foreignReferences, RefTypes.Run, run.RunId.Value, ct);
                    }
                }

                for (var i = 0; i < chunks.Count; i++)
                {
                    await using var command = new SqlCommand(
                        "INSERT INTO app.result_chunk (handle, chunk_no, tenant_id, rows_gzip) VALUES (@handle, @no, @tenant, @rows);", connection, transaction);
                    AddAnsi(command, "@handle", 30, handle);
                    AddInt(command, "@no", i);
                    command.Parameters.Add("@tenant", SqlDbType.UniqueIdentifier).Value = tenantId;
                    command.Parameters.Add("@rows", SqlDbType.VarBinary, -1).Value = chunks[i];
                    await command.ExecuteNonQueryAsync(ct);
                }

                await transaction.CommitAsync(ct);
                return true;
            },
            ct);

        metrics.ResultStored(tenantId, byteSize);
        return new(handle, await ViewOfAsync(run.Caller, run.ThreadId, handle, new(columns, rowCount, truncated, options.ChunkRows, aggregates), sample, ct));

        // Takes the pending rows, unless they would make the result too large; then they count nowhere.
        bool TryAddChunk()
        {
            var packed = ResultValues.Pack(pending);
            var fits = byteSize + packed.Length <= options.MaxCompressedBytes;
            if (fits)
            {
                byteSize += packed.Length;
                rowCount += pending.Count;
                hash.AppendData(packed);
                pending.ForEach(aggregator.Add);
                sample.AddRange(pending.Take(options.SampleRowsForModel - sample.Count));
                chunks.Add(protector.Protect(tenantId, packed));
            }

            pending.Clear();
            return fits;
        }
    }

    public Task<ResultPage> GetPageAsync(TenantUserContext caller, string handle, int offset, int size, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfLessThan(size, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(size, IResultStore.MaxPageSize);
        return database.UseAsync(
            caller,
            async connection =>
            {
                var result = await FindAsync(connection, caller, handle, ct);
                var rows = new List<object?[]>(size);
                var end = (int)Math.Min((long)offset + size, result.RowCount);
                for (var chunkNo = offset / result.ChunkRows; chunkNo * result.ChunkRows < end; chunkNo++)
                {
                    var first = chunkNo * result.ChunkRows;
                    var chunk = await ReadChunkAsync(connection, caller, handle, result, chunkNo, ct);
                    rows.AddRange(chunk.Take(end - first).Skip(offset - first));
                }

                return new ResultPage(result.Columns, rows, result.RowCount, result.Truncated);
            },
            ct);
    }

    public Task<ResultReader> OpenReaderAsync(TenantUserContext caller, string handle, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(caller);
        return database.UseAsync(
            caller,
            async connection =>
            {
                var result = await FindAsync(connection, caller, handle, ct);
                return new ResultReader(result.Columns, result.RowCount, result.Truncated, ReadAllAsync(caller, handle, result, CancellationToken.None));
            },
            ct);
    }

    public async Task<ModelResultView> GetModelViewAsync(TenantUserContext caller, string handle, int sampleRows, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentOutOfRangeException.ThrowIfNegative(sampleRows);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(sampleRows, IResultStore.MaxSampleRows);
        var (result, sample) = await database.UseAsync(
            caller,
            async connection =>
            {
                var result = await FindAsync(connection, caller, handle, ct);
                var count = Math.Min(sampleRows, options.SampleRowsForModel); // a chunk has at least 100 rows
                var sample = count > 0 && result.RowCount > 0 ? await ReadChunkAsync(connection, caller, handle, result, 0, ct) : [];
                return (result, sample.Take(count).ToList());
            },
            ct);
        return await ViewOfAsync(caller, result.ThreadId, handle, result, sample, ct);
    }

    public Task SaveAnswerAsync(TenantUserContext caller, DataAnswer answer, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(answer);
        var details = new AnswerDetails(
            answer.Spec, answer.Labels, answer.Units, answer.DataAsOf, answer.Kpi, answer.Scope, answer.ZeroBase, answer.NotLoaded, answer.Additive)
        {
            ComparedWith = answer.ComparedWith,
            OwnPeriods = answer.OwnPeriods,
            DatesUnreadable = answer.DatesUnreadable,
            IsDayUnknown = answer.IsDayUnknown,
        };
        return database.UseAsync(
            caller,
            async connection =>
            {
                await using var command = Command(connection, null, caller,
                    "UPDATE app.result_set SET answer_json = @answer WHERE handle = @handle AND tenant_id = @tenant AND user_id = @user;");
                AddAnsi(command, "@handle", 30, answer.View.ResultHandle);
                AddText(command, "@answer", -1, JsonSerializer.Serialize(details, Json));
                return await command.ExecuteNonQueryAsync(ct);
            },
            ct);
    }

    public Task<DataAnswer?> GetAnswerAsync(TenantUserContext caller, string handle, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(caller);
        return database.UseAsync(
            caller,
            async connection =>
            {
                var result = await FindAsync(connection, caller, handle, ct);
                return result.AnswerJson is not { } json || JsonSerializer.Deserialize<AnswerDetails>(json, Json) is not { } details
                    ? null
                    : new DataAnswer(details.Spec, new(handle, result.Columns, result.RowCount, result.Truncated, result.Aggregates, []), details.Labels)
                    {
                        Units = details.Units,
                        DataAsOf = details.DataAsOf,
                        Kpi = details.Kpi,
                        Scope = details.Scope,
                        ZeroBase = details.ZeroBase,
                        NotLoaded = details.NotLoaded,
                        Additive = details.Additive,
                        ComparedWith = details.ComparedWith,
                        OwnPeriods = details.OwnPeriods,
                        DatesUnreadable = details.DatesUnreadable,
                        IsDayUnknown = details.IsDayUnknown,
                    };
            },
            ct);
    }

    /// <summary>
    /// The one place that decides what the model sees of a result (E15 <c>IToolResultShaper</c>, UC-SEC-04 steps 3-5): at
    /// most 20 rows, and each value of a column with personal data as the token of the thread. When the token map cannot
    /// be stored, this throws and nothing goes to the model (E15 §3.4 E1).
    /// </summary>
    /// <exception cref="RunStoreException">The token map cannot be stored.</exception>
    private async Task<ModelResultView> ViewOfAsync(
        TenantUserContext caller, string? threadId, string handle, Header result, IEnumerable<object?[]> sample, CancellationToken ct)
    {
        var rows = sample.Take(IResultStore.MaxSampleRows).Select(row => (object?[])row.Clone()).ToList();
        var cells = new List<(object?[] Row, int Column)>();
        var values = new List<PiiValue>();
        foreach (var row in rows)
        {
            for (var i = 0; i < row.Length; i++)
            {
                if (row[i] is null || result.Columns[i].Kind is not { } kind)
                {
                    continue;
                }

                // A value that cannot get a token is not sent at all.
                if (threadId is null || TextOf(row[i]!) is not { Length: > 0 } text)
                {
                    row[i] = ModelResultView.MaskedValue;
                    continue;
                }

                cells.Add((row, i));
                values.Add(new(kind, text));
            }
        }

        if (values.Count > 0)
        {
            var tokens = await tokenizer.TokeniseAsync(caller, threadId!, values, ct);
            for (var i = 0; i < cells.Count; i++)
            {
                cells[i].Row[cells[i].Column] = tokens[i];
            }
        }

        return new(handle, result.Columns, result.RowCount, result.Truncated, result.Aggregates, rows);

        static string TextOf(object value) => value switch
        {
            string text => text,
            DateOnly day => day.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
            DateTime time => time.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture),
            _ => Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? "",
        };
    }

    /// <exception cref="NotFoundException">Unknown, expired or not one of the caller.</exception>
    private async Task<Header> FindAsync(SqlConnection connection, TenantUserContext caller, string handle, CancellationToken ct)
    {
        if (handle is null || !ResultHandle.IsValid(handle))
        {
            throw new NotFoundException(RefTypes.Result);
        }

        await using (var command = Command(connection, null, caller,
            """
            SELECT columns_json, row_count, truncated, chunk_rows, aggregates_json, answer_json, thread_id
            FROM app.result_set
            WHERE handle = @handle AND tenant_id = @tenant AND user_id = @user AND expires_at > @now;
            """))
        {
            AddAnsi(command, "@handle", 30, handle);
            AddTime(command, "@now", time.GetUtcNow());
            await using var reader = await command.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct))
            {
                return new(
                    JsonSerializer.Deserialize<List<ResultColumn>>(reader.GetString(0), Json)!,
                    reader.GetInt32(1),
                    reader.GetBoolean(2),
                    reader.GetInt32(3),
                    JsonSerializer.Deserialize<Dictionary<string, ColumnAggregates>>(reader.GetString(4), Json)!)
                {
                    AnswerJson = await reader.IsDBNullAsync(5, ct) ? null : reader.GetString(5),
                    ThreadId = await reader.IsDBNullAsync(6, ct) ? null : reader.GetString(6),
                };
            }
        }

        throw await OwnedRows.NotFoundAsync(connection, caller, foreignReferences, RefTypes.Result, handle, ct);
    }

    private async Task<List<object?[]>> ReadChunkAsync(
        SqlConnection connection, TenantUserContext caller, string handle, Header result, int chunkNo, CancellationToken ct)
    {
        await using var command = Command(connection, null, caller,
            """
            SELECT c.rows_gzip
            FROM app.result_chunk AS c
            JOIN app.result_set AS s ON s.handle = c.handle
            WHERE c.handle = @handle AND c.chunk_no = @no AND c.tenant_id = @tenant
              AND s.tenant_id = @tenant AND s.user_id = @user AND s.expires_at > @now;
            """);
        AddAnsi(command, "@handle", 30, handle);
        AddInt(command, "@no", chunkNo);
        AddTime(command, "@now", time.GetUtcNow());
        return await command.ExecuteScalarAsync(ct) is byte[] encrypted
            ? ResultValues.Unpack(result.Columns, protector.Unprotect(caller.TenantId, encrypted))
            : throw new NotFoundException(RefTypes.Result); // it has expired since the first query
    }

    // A connection per chunk, so that a slow reader does not hold one.
    private async IAsyncEnumerable<object?[]> ReadAllAsync(
        TenantUserContext caller, string handle, Header result, [EnumeratorCancellation] CancellationToken ct)
    {
        for (var chunkNo = 0; chunkNo * result.ChunkRows < result.RowCount; chunkNo++)
        {
            var no = chunkNo;
            foreach (var row in await database.UseAsync(caller, connection => ReadChunkAsync(connection, caller, handle, result, no, ct), ct))
            {
                yield return row;
            }
        }
    }

    private sealed record Header(
        IReadOnlyList<ResultColumn> Columns, int RowCount, bool Truncated, int ChunkRows, Dictionary<string, ColumnAggregates> Aggregates)
    {
        public string? AnswerJson { get; init; }

        /// <summary>The thread whose token map the tokens of the result belong to.</summary>
        public string? ThreadId { get; init; }
    }

    /// <summary>A <see cref="DataAnswer"/> without its rows, as it is stored.</summary>
    private sealed record AnswerDetails(
        QuerySpec Spec,
        QueryLabels Labels,
        IReadOnlyList<MeasureUnit> Units,
        IReadOnlyList<DatasetDate> DataAsOf,
        KpiChoice? Kpi,
        ScopeLabel? Scope,
        IReadOnlyList<ZeroBase> ZeroBase,
        IReadOnlyList<NotLoaded> NotLoaded,
        IReadOnlyList<string> Additive)
    {
        public IReadOnlyList<DateRange> ComparedWith { get; init; } = [];

        public IReadOnlyDictionary<string, DateRange> OwnPeriods { get; init; } = new Dictionary<string, DateRange>();

        public bool DatesUnreadable { get; init; }

        public bool IsDayUnknown { get; init; }
    }
}
