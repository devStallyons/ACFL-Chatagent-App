using System.Data;
using System.Text.Encodings.Web;
using System.Text.Json;
using Colorfly.Agent.Core.Audit;
using Colorfly.Agent.Core.Runs;
using Colorfly.Agent.Core.Tenancy;
using Colorfly.Agent.Infrastructure.Runs;
using Microsoft.Data.SqlClient;
using static Colorfly.Agent.Infrastructure.Runs.AgentDatabase;

namespace Colorfly.Agent.Eval.Golden;

/// <inheritdoc cref="IGoldenSetStore"/>
internal sealed class GoldenSetStore(AgentDatabase database, IAuditLog audit, TimeProvider time) : IGoldenSetStore
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public async Task<bool> ImportAsync(GoldenSet goldenSet, Actor actor, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(goldenSet);
        ArgumentNullException.ThrowIfNull(actor);
        try
        {
            return await database.UseWithoutTenantAsync(connection => ImportAsync(connection, goldenSet, actor, ct), ct);
        }
        catch (AuditWriteException ex)
        {
            throw new TenantAdminException(TenantAdminError.AuditUnavailable, ex.Message);
        }
        catch (RunStoreException ex)
        {
            throw new TenantAdminException(TenantAdminError.RegistryUnavailable, ex.Message);
        }
    }

    public Task<GoldenSet?> GetAsync(string setVersion, CancellationToken ct) => database.UseWithoutTenantAsync(
        async connection =>
        {
            await using var command = new SqlCommand(
                """
                SELECT snapshot_id, default_as_of, sha256 FROM app.golden_set_version WHERE set_version = @set;

                SELECT question_id, question, language, tags_json, role, user_ref, as_of, expected_json, chain_id, step, seed_id, tenant_scope
                FROM app.golden_question WHERE set_version = @set ORDER BY position;
                """,
                connection);
            AddText(command, "@set", 40, setVersion);
            await using var reader = await command.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct))
            {
                return null;
            }

            var (snapshot, asOf, hash) = (reader.GetString(0), reader.GetDateTimeOffset(1), reader.GetString(2));
            await reader.NextResultAsync(ct);
            var questions = new List<GoldenQuestion>();
            while (await reader.ReadAsync(ct))
            {
                questions.Add(new(
                    reader.GetString(0), reader.GetString(1), reader.GetString(2), JsonSerializer.Deserialize<string[]>(reader.GetString(3), Json)!,
                    reader.GetString(4), reader.GetString(5), reader.GetDateTimeOffset(6), JsonSerializer.Deserialize<Expectation>(reader.GetString(7), Json)!)
                {
                    ChainId = reader.IsDBNull(8) ? null : reader.GetString(8),
                    Step = reader.IsDBNull(9) ? null : reader.GetByte(9),
                    SeedId = reader.IsDBNull(10) ? null : reader.GetString(10),
                    TenantScope = reader.GetString(11),
                });
            }

            return new GoldenSet(setVersion, snapshot, asOf, hash, questions);
        },
        ct);

    private async Task<bool> ImportAsync(SqlConnection connection, GoldenSet set, Actor actor, CancellationToken ct)
    {
        var stats = SetStats.Of(set.Questions);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(ct);
        await using (var find = new SqlCommand("SELECT sha256 FROM app.golden_set_version WITH (UPDLOCK, HOLDLOCK) WHERE set_version = @set;", connection, transaction))
        {
            AddText(find, "@set", 40, set.Version);
            if (await find.ExecuteScalarAsync(ct) is string stored)
            {
                return stored == set.Sha256
                    ? false
                    : throw new TenantAdminException(
                        TenantAdminError.Conflict, $"version_conflict: {set.Version} was imported with other content. A version never changes; make a new one.");
            }
        }

        await using (var insert = new SqlCommand(
            """
            INSERT INTO app.golden_set_version (set_version, snapshot_id, default_as_of, sha256, stats_json, imported_by, imported_at)
            VALUES (@set, @snapshot, @asOf, @hash, @stats, @by, @now);
            """,
            connection,
            transaction))
        {
            AddText(insert, "@set", 40, set.Version);
            AddText(insert, "@snapshot", 64, set.SnapshotId);
            insert.Parameters.Add("@asOf", SqlDbType.DateTimeOffset).Value = set.DefaultAsOf;
            insert.Parameters.Add("@hash", SqlDbType.Char, 64).Value = set.Sha256;
            AddText(insert, "@stats", -1, JsonSerializer.Serialize(stats, Json));
            AddText(insert, "@by", 128, actor.Name);
            AddTime(insert, "@now", time.GetUtcNow());
            await insert.ExecuteNonQueryAsync(ct);
        }

        for (var i = 0; i < set.Questions.Count; i++)
        {
            await AddAsync(transaction, set.Version, i + 1, set.Questions[i], ct);
        }

        await audit.WriteEventAsync(
            new("golden.imported", actor.Name, AuditOutcome.Succeeded)
            {
                Payload = new Dictionary<string, object?>
                {
                    ["osUser"] = actor.OsUser,
                    ["setVersion"] = set.Version,
                    ["sha256"] = set.Sha256,
                    ["questions"] = stats.Questions,
                    ["chains"] = stats.Chains,
                },
            },
            CancellationToken.None);
        await transaction.CommitAsync(CancellationToken.None);
        return true;
    }

    private static async Task AddAsync(SqlTransaction transaction, string version, int position, GoldenQuestion question, CancellationToken ct)
    {
        await using var command = new SqlCommand(
            """
            INSERT INTO app.golden_question
                (set_version, question_id, position, chain_id, step, question, language, tags_json, expected_kind, expected_tier, expected_json,
                 role, user_ref, seed_id, as_of, tenant_scope)
            VALUES (@set, @id, @position, @chain, @step, @question, @language, @tags, @kind, @tier, @expected, @role, @user, @seed, @asOf, @scope);
            """,
            transaction.Connection,
            transaction);
        AddText(command, "@set", 40, version);
        AddText(command, "@id", 40, question.Id);
        AddInt(command, "@position", position);
        AddText(command, "@chain", 40, question.ChainId);
        AddInt(command, "@step", question.Step);
        AddText(command, "@question", 2_000, question.Question);
        AddAnsi(command, "@language", 10, question.Language);
        AddText(command, "@tags", -1, JsonSerializer.Serialize(question.Tags, Json));
        AddAnsi(command, "@kind", 20, JsonSerializer.SerializeToElement(question.Expected.Kind, Json).GetString());
        AddInt(command, "@tier", question.Expected.Tier);
        AddText(command, "@expected", -1, JsonSerializer.Serialize(question.Expected, Json));
        AddAnsi(command, "@role", 16, question.Role);
        AddText(command, "@user", 40, question.UserRef);
        AddText(command, "@seed", 10, question.SeedId);
        command.Parameters.Add("@asOf", SqlDbType.DateTimeOffset).Value = question.AsOf;
        AddText(command, "@scope", 200, question.TenantScope);
        await command.ExecuteNonQueryAsync(ct);
    }
}
