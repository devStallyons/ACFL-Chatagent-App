using System.Data;
using System.Text.Json;
using Colorfly.Agent.Core.Jobs;
using Colorfly.Agent.Core.Runs;
using Colorfly.Agent.Infrastructure.Runs;
using Microsoft.Data.SqlClient;

namespace Colorfly.Agent.Infrastructure.Voice;

/// <summary>One <c>app.voice_transcription</c> row: metadata only, never audio or text (E12 §6).</summary>
internal sealed record TranscriptionRow(Guid Id, string Provider, string? Model, string Status, int SizeBytes, int TotalLatencyMs, DateTimeOffset CreatedAt)
{
    public string? ThreadId { get; init; }

    public string? Format { get; init; }

    public int? DurationMs { get; init; }

    public string? Language { get; init; }

    public bool CodeMix { get; init; }

    public double? Confidence { get; init; }

    public int? TextLength { get; init; }

    public byte[]? TextSha256 { get; init; }

    public int? VendorLatencyMs { get; init; }

    public string? ErrorCode { get; init; }
}

/// <summary>The tables <c>app.voice_transcription</c> and <c>app.voice_vocabulary</c>.</summary>
internal sealed class VoiceStore(AgentDatabase database)
{
    /// <exception cref="RunStoreException">The agent database cannot be used.</exception>
    public Task AddAsync(TenantUserContext caller, TranscriptionRow row, CancellationToken ct) => database.UseAsync(
        caller,
        async connection =>
        {
            await using var command = AgentDatabase.Command(
                connection,
                null,
                caller,
                """
                INSERT INTO app.voice_transcription
                    (transcription_id, tenant_id, user_id, thread_id, provider, model, format, size_bytes, duration_ms, language, code_mix,
                     confidence, text_length, text_sha256, vendor_latency_ms, total_latency_ms, status, error_code, created_at)
                VALUES (@id, @tenant, @user, @thread, @provider, @model, @format, @size, @duration, @language, @codeMix,
                     @confidence, @length, @sha, @vendor, @total, @status, @error, @created);
                """);
            command.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = row.Id;
            AgentDatabase.AddText(command, "@thread", 64, row.ThreadId);
            AgentDatabase.AddAnsi(command, "@provider", 16, row.Provider);
            AgentDatabase.AddText(command, "@model", 64, row.Model is { Length: > 64 } model ? model[..64] : row.Model);
            AgentDatabase.AddAnsi(command, "@format", 8, row.Format);
            AgentDatabase.AddInt(command, "@size", row.SizeBytes);
            AgentDatabase.AddInt(command, "@duration", row.DurationMs);
            AgentDatabase.AddAnsi(command, "@language", 8, row.Language);
            AgentDatabase.AddBit(command, "@codeMix", row.CodeMix);
            command.Parameters.Add(new SqlParameter("@confidence", SqlDbType.Decimal) { Precision = 4, Scale = 3, Value = row.Confidence is { } c ? Math.Round((decimal)Math.Clamp(c, 0, 1), 3) : DBNull.Value });
            AgentDatabase.AddInt(command, "@length", row.TextLength);
            command.Parameters.Add("@sha", SqlDbType.Binary, 32).Value = (object?)row.TextSha256 ?? DBNull.Value;
            AgentDatabase.AddInt(command, "@vendor", row.VendorLatencyMs);
            AgentDatabase.AddInt(command, "@total", row.TotalLatencyMs);
            AgentDatabase.AddAnsi(command, "@status", 16, row.Status);
            AgentDatabase.AddAnsi(command, "@error", 32, row.ErrorCode);
            AgentDatabase.AddTime(command, "@created", row.CreatedAt);
            return await command.ExecuteNonQueryAsync(ct);
        },
        ct);

    /// <summary>The latest vocabulary of a tenant (UC-VOX-03); empty when none was built.</summary>
    /// <exception cref="RunStoreException">The agent database cannot be used.</exception>
    public Task<IReadOnlyList<string>> ReadHintsAsync(Guid tenantId, CancellationToken ct) => database.UseAsync<IReadOnlyList<string>>(
        tenantId,
        async connection =>
        {
            await using var command = new SqlCommand("SELECT TOP (1) terms_json FROM app.voice_vocabulary WHERE tenant_id = @tenant ORDER BY version DESC;", connection);
            command.Parameters.Add("@tenant", SqlDbType.UniqueIdentifier).Value = tenantId;
            if (await command.ExecuteScalarAsync(ct) is not string json)
            {
                return [];
            }

            try
            {
                return JsonSerializer.Deserialize<List<string>>(json) is { } terms ? [.. terms.Where(term => !string.IsNullOrWhiteSpace(term))] : [];
            }
            catch (JsonException)
            {
                return [];
            }
        },
        ct);

    /// <summary>
    /// Stores a new version of the tenant's vocabulary and keeps the latest 3 (E12 §6). Gives the new version. One
    /// transaction: a refresh at the same moment waits for this one and takes the next version.
    /// </summary>
    /// <exception cref="RunStoreException">The agent database cannot be used.</exception>
    public Task<int> AddVocabularyAsync(Guid tenantId, string termsJson, int termCount, byte[] sha256, DateTimeOffset builtAt, CancellationToken ct) => database.UseAsync(
        tenantId,
        async connection =>
        {
            await using var command = new SqlCommand(
                """
                SET XACT_ABORT ON;
                BEGIN TRANSACTION;
                DECLARE @version int = ISNULL((SELECT MAX(version) FROM app.voice_vocabulary WITH (UPDLOCK, HOLDLOCK) WHERE tenant_id = @tenant), 0) + 1;
                INSERT INTO app.voice_vocabulary (tenant_id, version, terms_json, term_count, sha256, built_at)
                VALUES (@tenant, @version, @terms, @count, @sha, @built);
                WITH ranked AS (SELECT ROW_NUMBER() OVER (ORDER BY version DESC) AS n FROM app.voice_vocabulary WHERE tenant_id = @tenant)
                DELETE FROM ranked WHERE n > 3;
                COMMIT;
                SELECT @version;
                """,
                connection);
            command.Parameters.Add("@tenant", SqlDbType.UniqueIdentifier).Value = tenantId;
            command.Parameters.Add("@terms", SqlDbType.NVarChar, -1).Value = termsJson;
            AgentDatabase.AddInt(command, "@count", termCount);
            command.Parameters.Add("@sha", SqlDbType.Binary, 32).Value = sha256;
            AgentDatabase.AddTime(command, "@built", builtAt);
            return (int)(await command.ExecuteScalarAsync(ct))!;
        },
        ct);

    /// <summary>Deletes rows past retention and vocabularies beyond the latest 3 of each tenant. Gives the rows deleted.</summary>
    /// <exception cref="RunStoreException">The agent database cannot be used.</exception>
    /// <param name="job">The purge, on whose audited system connection every tenant is read.</param>
    public Task<int> PurgeAsync(SystemJob job, DateTimeOffset before, CancellationToken ct) => database.UseForJobAsync(
        job,
        async connection =>
        {
            await using var command = new SqlCommand(
                """
                DELETE TOP (5000) FROM app.voice_transcription WHERE created_at < @before;
                DECLARE @rows int = @@ROWCOUNT;
                WITH ranked AS (SELECT ROW_NUMBER() OVER (PARTITION BY tenant_id ORDER BY version DESC) AS n FROM app.voice_vocabulary)
                DELETE FROM ranked WHERE n > 3;
                SELECT @rows;
                """,
                connection);
            AgentDatabase.AddTime(command, "@before", before);
            return (int)(await command.ExecuteScalarAsync(ct))!;
        },
        ct);
}
