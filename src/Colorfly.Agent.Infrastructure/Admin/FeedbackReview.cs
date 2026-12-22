using System.Data;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Colorfly.Agent.Catalogue.Loading;
using Colorfly.Agent.Core.Admin;
using Colorfly.Agent.Core.Audit;
using Colorfly.Agent.Core.Jobs;
using Colorfly.Agent.Core.Runs;
using Colorfly.Agent.Core.Tenancy;
using Colorfly.Agent.Core.Text;
using Colorfly.Agent.Infrastructure.Catalogues;
using Colorfly.Agent.Infrastructure.Runs;
using Microsoft.Data.SqlClient;
using static Colorfly.Agent.Infrastructure.Runs.AgentDatabase;

namespace Colorfly.Agent.Infrastructure.Admin;

/// <inheritdoc cref="IFeedbackReview"/>
/// <remarks>
/// Feedback rows are written by E08 (<c>app.feedback</c>); the status <c>New</c> there is <c>Open</c> here. The summary of a run
/// comes from <c>audit.audit_run</c>, whose question is masked already; comments and texts are masked here
/// (<see cref="Redactor.MaskText"/>: mail addresses, mobile numbers, Aadhaar and PAN). Full PII tokenisation is E15.
/// </remarks>
/// <remarks>
/// Review is platform-admin work over the feedback of every tenant (admin listener and CLI only, never <c>/v1</c>), so it
/// reads and changes <c>app.feedback</c> on the audited system connection of <see cref="SystemJob.AdminFeedbackReview"/>
/// (FR-SEC-009). Promotions have no tenant column.
/// </remarks>
internal sealed class FeedbackReview(
    AgentDatabase database, ITenantRegistry tenants, ExampleChecker checker, ExampleAdmin examples, IAuditLog audit, TimeProvider time) : IFeedbackReview
{
    public const string Open = "Open";

    private const int MaxExport = 1_000;

    private const string FeedbackColumns =
        "f.feedback_id, f.tenant_id, f.run_id, f.user_id, f.rating, f.review_status, f.cause, f.review_note, f.comment, f.created_at, f.reviewed_by, f.reviewed_at";

    private const string PromotionColumns =
        "promotion_id, feedback_id, target, status, payload_json, created_by, created_at, exported_at, applied_version, applied_at";

    private static readonly string[] Statuses = [Open, "Reviewed", "Promoted", "Dismissed", "Closed"];

    private static readonly string[] Targets = ["example", "golden"];

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public Task<AdminPage<FeedbackItem>> ListAsync(FeedbackFilter filter, int page, int pageSize, CancellationToken ct) => TranslateAsync(() =>
    {
        ArgumentNullException.ThrowIfNull(filter);
        var status = filter.Status is null ? null : Statuses.FirstOrDefault(known => known.Equals(filter.Status, StringComparison.OrdinalIgnoreCase))
            ?? throw Invalid("status", $"must be one of {string.Join(", ", Statuses)}");
        if (filter.Rating is not (null or "up" or "down"))
        {
            throw Invalid("rating", "must be up or down");
        }

        return database.UseForJobAsync(
            SystemJob.AdminFeedbackReview,
            async connection =>
            {
                await using var command = new SqlCommand(
                    $"""
                    SELECT {FeedbackColumns}, COUNT(*) OVER ()
                    FROM app.feedback AS f
                    WHERE (@status IS NULL OR f.review_status = @status) AND (@rating IS NULL OR f.rating = @rating)
                      AND (@tenant IS NULL OR f.tenant_id = @tenant) AND (@from IS NULL OR f.created_at >= @from) AND (@to IS NULL OR f.created_at < @to)
                    ORDER BY f.created_at DESC, f.feedback_id OFFSET @skip ROWS FETCH NEXT @take ROWS ONLY;
                    """,
                    connection);
                AddAnsi(command, "@status", 16, status == Open ? "New" : status);
                AddAnsi(command, "@rating", 4, filter.Rating);
                command.Parameters.Add("@tenant", SqlDbType.UniqueIdentifier).Value = (object?)filter.TenantId ?? DBNull.Value;
                AddOptionalTime(command, "@from", filter.From);
                AddOptionalTime(command, "@to", filter.To);
                AddInt(command, "@skip", (page - 1) * pageSize);
                AddInt(command, "@take", pageSize);
                var items = new List<FeedbackItem>();
                var total = 0;
                await using var reader = await command.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    items.Add(ItemOf(reader));
                    total = reader.GetInt32(12);
                }

                return new AdminPage<FeedbackItem>(items, page, pageSize, total);
            },
            ct);
    });

    public Task<FeedbackDetail> GetAsync(Guid feedbackId, CancellationToken ct) => TranslateAsync(() => database.UseForJobAsync(
        SystemJob.AdminFeedbackReview,
        async connection =>
        {
            await using var command = new SqlCommand(
                $"""
                SELECT {FeedbackColumns} FROM app.feedback AS f WHERE f.feedback_id = @id;

                SELECT a.question_masked, a.role, a.outcome, a.tier, a.report_id, a.metric_spec_json, a.params_json, a.final_sql, a.guard_outcome,
                       a.guard_reasons_json, a.sql_attempts, a.rows_returned, a.truncated, a.error_code, a.catalogue_version, a.prompt_version,
                       a.tool_schema_version, a.build_sha, a.started_at_utc,
                       (SELECT TOP (1) JSON_VALUE(p.content_json, '$.text')
                        FROM app.message AS m JOIN app.message_part AS p ON p.message_id = m.message_id
                        WHERE m.run_id = a.run_id AND m.role = 'assistant' AND p.part_type = 'custom' AND p.name = N'colorfly.interpretation'
                        ORDER BY m.seq DESC, p.part_no)
                FROM app.feedback AS f
                JOIN audit.audit_run AS a ON a.run_id = f.run_id AND a.tenant_id = f.tenant_id
                WHERE f.feedback_id = @id;
                """,
                connection);
            command.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = feedbackId;
            await using var reader = await command.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct))
            {
                throw NotFound();
            }

            var item = ItemOf(reader);
            await reader.NextResultAsync(ct);
            FeedbackRunSummary? run = null;
            if (await reader.ReadAsync(ct))
            {
                run = new(
                    Redactor.MaskText(reader.GetString(0)),
                    Text(reader, 19) is { } line ? Redactor.MaskText(line) : null,
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.IsDBNull(3) ? null : reader.GetByte(3),
                    Text(reader, 4),
                    Text(reader, 5) is { } spec ? Redactor.MaskJson(spec) : null,
                    Text(reader, 6) is { } parameters ? Redactor.MaskJson(parameters) : null,
                    Text(reader, 7) is { } sql ? Redactor.MaskText(sql) : null,
                    Text(reader, 8),
                    Text(reader, 9),
                    reader.GetByte(10),
                    reader.IsDBNull(11) ? null : reader.GetInt32(11),
                    reader.IsDBNull(12) ? null : reader.GetBoolean(12),
                    Text(reader, 13),
                    reader.GetString(14),
                    reader.GetString(15),
                    reader.GetString(16),
                    reader.GetString(17),
                    Utc(reader, 18));
            }

            return new FeedbackDetail(item, run);
        },
        ct));

    public Task<FeedbackItem> ReviewAsync(Guid feedbackId, string cause, string? note, Actor actor, CancellationToken ct) => TranslateAsync(async () =>
    {
        CheckActor(actor);
        var fields = new List<FieldError>();
        if (!IFeedbackReview.Causes.Contains(cause ?? "", StringComparer.Ordinal))
        {
            fields.Add(new("cause", $"must be one of {string.Join(", ", IFeedbackReview.Causes)}"));
        }

        note = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
        if (note?.Length > IFeedbackReview.MaxNoteLength)
        {
            fields.Add(new("note", string.Create(CultureInfo.InvariantCulture, $"at most {IFeedbackReview.MaxNoteLength} characters")));
        }

        if (fields.Count > 0)
        {
            throw new TenantAdminException(TenantAdminError.ValidationFailed, "Nothing was changed.") { Fields = fields };
        }

        var status = cause == "no_issue" ? "Dismissed" : "Reviewed";
        var (found, before) = await database.UseForJobAsync(
            SystemJob.AdminFeedbackReview,
            async connection =>
            {
                await using var command = new SqlCommand(
                    """
                    DECLARE @before varchar(16), @found bit = 0;
                    SELECT @found = 1, @before = review_status FROM app.feedback WITH (UPDLOCK) WHERE feedback_id = @id;
                    UPDATE app.feedback
                    SET cause = @cause, review_note = @note, reviewed_by = @by, reviewed_at = @at, review_status = @status
                    WHERE feedback_id = @id AND (review_status IS NULL OR review_status <> 'Promoted');
                    SELECT @found, @before;
                    """,
                    connection);
                command.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = feedbackId;
                AddText(command, "@cause", 200, cause);
                AddText(command, "@note", IFeedbackReview.MaxNoteLength, note);
                AddText(command, "@by", 128, actor.Name);
                AddTime(command, "@at", time.GetUtcNow());
                AddAnsi(command, "@status", 16, status);
                await using var reader = await command.ExecuteReaderAsync(ct);
                await reader.ReadAsync(ct);
                return (reader.GetBoolean(0), reader.IsDBNull(1) ? null : reader.GetString(1));
            },
            ct);
        if (!found)
        {
            throw NotFound();
        }

        if (before == "Promoted")
        {
            throw new TenantAdminException(TenantAdminError.Conflict, "The feedback has been promoted; its review cannot change any more.");
        }

        var item = (await GetAsync(feedbackId, ct)).Feedback;
        await AuditAsync("feedback.reviewed", actor, item, new() { ["cause"] = cause, ["status"] = item.Status, ["noteLength"] = note?.Length ?? 0 });
        return item;
    });

    public Task<Promotion> PromoteAsync(Guid feedbackId, PromotionInput input, Actor actor, CancellationToken ct) => TranslateAsync(async () =>
    {
        ArgumentNullException.ThrowIfNull(input);
        CheckActor(actor);
        var feedback = (await GetAsync(feedbackId, ct)).Feedback;
        var fields = Check(input);
        if (fields.Count > 0)
        {
            throw new TenantAdminException(TenantAdminError.ValidationFailed, "Nothing was stored.") { Fields = fields };
        }

        // Step 5 of E14 §3.7: the guard of E07 with the profile of the model (5a: 400 with the reason).
        var sql = input.Sql?.Trim();
        if (sql is { Length: > 0 } && ExampleChecker.Guard(checker.GuardFor(await examples.ViewsFolderAsync(ct)), sql).Reason is { } reason)
        {
            throw Invalid("sql", reason);
        }

        if (feedback.Status is not ("Reviewed" or "Promoted"))
        {
            throw new TenantAdminException(TenantAdminError.Conflict, "Only a reviewed feedback can be promoted; review it first, with a cause other than no_issue.");
        }

        var payload = new PromotionPayload(
            input.Question.Trim(), sql, input.SpecJson, input.ExpectedTier, input.Language, [.. input.Tags.Select(tag => tag.Trim())], feedback.RunId);
        var id = Guid.CreateVersion7();
        var at = time.GetUtcNow();
        var stored = await database.UseForJobAsync(
            SystemJob.AdminFeedbackReview,
            async connection =>
            {
                await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(ct);
                await using var command = new SqlCommand(
                    """
                    UPDATE app.feedback SET review_status = 'Promoted' WHERE feedback_id = @feedback AND review_status IN ('Reviewed', 'Promoted');
                    IF @@ROWCOUNT = 1
                        INSERT INTO app.promotion (promotion_id, feedback_id, target, payload_json, status, created_by, created_at)
                        VALUES (@id, @feedback, @target, @payload, 'Pending', @by, @at);
                    SELECT @@ROWCOUNT;
                    """,
                    connection,
                    transaction);
                command.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = id;
                command.Parameters.Add("@feedback", SqlDbType.UniqueIdentifier).Value = feedbackId;
                AddAnsi(command, "@target", 8, input.Target);
                AddText(command, "@payload", -1, JsonSerializer.Serialize(payload, Json));
                AddText(command, "@by", 100, Cut(actor.Name, 100));
                AddTime(command, "@at", at);
                var rows = (int)(await command.ExecuteScalarAsync(ct))!;
                await transaction.CommitAsync(CancellationToken.None);
                return rows == 1;
            },
            ct);
        if (!stored)
        {
            throw new TenantAdminException(TenantAdminError.Conflict, "The review of the feedback has changed; read it again.");
        }

        await AuditAsync("feedback.promoted", actor, feedback, new() { ["promotionId"] = id, ["target"] = input.Target });
        return await GetPromotionAsync(id, ct);
    });

    public Task<AdminPage<Promotion>> ListPromotionsAsync(string? status, string? target, int page, int pageSize, CancellationToken ct) => TranslateAsync(() =>
    {
        status = status is null ? null : new[] { Promotion.Pending, Promotion.Exported, Promotion.Applied }.FirstOrDefault(known => known.Equals(status, StringComparison.OrdinalIgnoreCase))
            ?? throw Invalid("status", "must be Pending, Exported or Applied");
        if (target is not null && !Targets.Contains(target, StringComparer.Ordinal))
        {
            throw Invalid("target", "must be example or golden");
        }

        return database.UseWithoutTenantAsync(
            async connection =>
            {
                await using var command = new SqlCommand(
                    $"""
                    SELECT {PromotionColumns}, COUNT(*) OVER () FROM app.promotion
                    WHERE (@status IS NULL OR status = @status) AND (@target IS NULL OR target = @target)
                    ORDER BY created_at, promotion_id OFFSET @skip ROWS FETCH NEXT @take ROWS ONLY;
                    """,
                    connection);
                AddAnsi(command, "@status", 10, status);
                AddAnsi(command, "@target", 8, target);
                AddInt(command, "@skip", (page - 1) * pageSize);
                AddInt(command, "@take", pageSize);
                var items = new List<Promotion>();
                var total = 0;
                await using var reader = await command.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    items.Add(PromotionOf(reader));
                    total = reader.GetInt32(10);
                }

                return new AdminPage<Promotion>(items, page, pageSize, total);
            },
            ct);
    });

    public Task<Promotion> GetPromotionAsync(Guid promotionId, CancellationToken ct) => TranslateAsync(() => database.UseWithoutTenantAsync(
        async connection =>
        {
            await using var command = new SqlCommand($"SELECT {PromotionColumns} FROM app.promotion WHERE promotion_id = @id;", connection);
            command.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = promotionId;
            await using var reader = await command.ExecuteReaderAsync(ct);
            return await reader.ReadAsync(ct)
                ? PromotionOf(reader)
                : throw new TenantAdminException(TenantAdminError.NotFound, "There is no promotion with this id.");
        },
        ct));

    public Task<IReadOnlyList<ExportedPromotion>> ExportAsync(string target, string folder, Actor actor, CancellationToken ct) => TranslateAsync<IReadOnlyList<ExportedPromotion>>(async () =>
    {
        ArgumentNullException.ThrowIfNull(folder);
        CheckActor(actor);
        if (!Targets.Contains(target ?? "", StringComparer.Ordinal))
        {
            throw Invalid("--target", "must be example or golden");
        }

        var pending = (await ListPromotionsAsync(Promotion.Pending, target, 1, MaxExport, ct)).Items;
        var written = new List<ExportedPromotion>();
        try
        {
            Directory.CreateDirectory(folder);
            foreach (var promotion in pending)
            {
                var file = Path.Combine(folder, $"promotion-{promotion.PromotionId:N}.yaml");
                await File.WriteAllTextAsync(file, target == "example" ? ExampleYaml(promotion) : GoldenYaml(promotion), new UTF8Encoding(false), ct);
                written.Add(new(promotion.PromotionId, file));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw Invalid("--out", "the folder cannot be written");
        }

        if (written.Count == 0)
        {
            return written;
        }

        await database.UseWithoutTenantAsync(
            async connection =>
            {
                await using var command = new SqlCommand(
                    """
                    UPDATE app.promotion SET status = 'Exported', exported_by = @by, exported_at = @at
                    WHERE status = 'Pending' AND promotion_id IN (SELECT CAST([value] AS uniqueidentifier) FROM OPENJSON(@ids));
                    """,
                    connection);
                AddText(command, "@by", 100, Cut(actor.Name, 100));
                AddTime(command, "@at", time.GetUtcNow());
                AddText(command, "@ids", -1, JsonSerializer.Serialize(written.Select(item => item.PromotionId)));
                return await command.ExecuteNonQueryAsync(ct);
            },
            ct);
        await audit.WriteEventAsync(
            new("promotion.exported", actor.Name, AuditOutcome.Succeeded)
            {
                Payload = new Dictionary<string, object?>
                {
                    ["target"] = target,
                    ["promotionIds"] = written.Select(item => item.PromotionId).ToList(),
                    ["actorType"] = ActorTypeOf(actor),
                    ["osUser"] = actor.OsUser,
                },
            },
            CancellationToken.None);
        return written;
    });

    /// <summary>The file for <c>catalogue/examples/</c>: one example whose id names the promotion, so that a publish can mark it Applied.</summary>
    internal static string ExampleYaml(Promotion promotion) => ExampleFiles.Write(
        [new ExampleEntry($"promotion-{promotion.PromotionId:N}", "", promotion.Question, promotion.Language, promotion.Sql ?? "", promotion.Tags, promotion.PromotionId)],
        $"Promoted from feedback {promotion.FeedbackId:D} by {promotion.CreatedBy} (E14 3.7).\nReview it, replace literal values of the tenant, and put it in catalogue/examples/.");

    /// <summary>A draft question for <c>eval/golden/&lt;setVersion&gt;/questions/</c> (E14 §7.2); the analyst completes id, role and userRef.</summary>
    internal static string GoldenYaml(Promotion promotion)
    {
        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture, $"# Promoted from feedback {promotion.FeedbackId:D} by {promotion.CreatedBy} (E14 3.7), promotion {promotion.PromotionId:D}.\n");
        text.Append("# A draft: give it an id GQ-NNNN, a role and a userRef, then golden validate.\n");
        text.Append("- id: GQ-TODO\n  draft: true\n");
        text.Append("  question: ").Append(JsonSerializer.Serialize(promotion.Question)).Append('\n');
        text.Append("  language: ").Append(promotion.Language).Append('\n');
        text.Append("  role: TODO\n  userRef: TODO\n");
        text.Append("  tags: ").Append(JsonSerializer.Serialize(promotion.Tags)).Append('\n');
        text.Append("  expected:\n    kind: resultSet\n");
        text.Append(CultureInfo.InvariantCulture, $"    tier: {promotion.ExpectedTier}\n");
        text.Append("    reference:\n");
        if (promotion.Sql is { } sql)
        {
            text.Append("      kind: sql\n      sql: |-\n");
            foreach (var line in sql.ReplaceLineEndings("\n").Split('\n'))
            {
                text.Append("        ").Append(line.TrimEnd()).Append('\n');
            }
        }
        else
        {
            text.Append(promotion.ExpectedTier == 1 ? "      kind: report\n      report: " : "      kind: metric\n      metric: ").Append(promotion.SpecJson).Append('\n');
        }

        return text.ToString();
    }

    private static List<FieldError> Check(PromotionInput input)
    {
        var fields = new List<FieldError>();
        if (!Targets.Contains(input.Target ?? "", StringComparer.Ordinal))
        {
            fields.Add(new("target", "must be example or golden"));
            return fields;
        }

        var example = input.Target == "example";
        var maxQuestion = example ? ExampleFiles.MaxQuestion : 2_000;
        if (string.IsNullOrWhiteSpace(input.Question) || input.Question.Trim().Length > maxQuestion)
        {
            fields.Add(new("question", string.Create(CultureInfo.InvariantCulture, $"is required, at most {maxQuestion} characters")));
        }

        if (!ExampleFiles.Languages.Contains(input.Language ?? "", StringComparer.Ordinal))
        {
            fields.Add(new("language", $"must be one of {string.Join(", ", ExampleFiles.Languages)}"));
        }

        if (input.Tags is null || input.Tags.Count > ExampleFiles.MaxTags || input.Tags.Any(tag => string.IsNullOrWhiteSpace(tag) || tag.Trim().Length > ExampleFiles.MaxTag))
        {
            fields.Add(new("tags", string.Create(CultureInfo.InvariantCulture, $"at most {ExampleFiles.MaxTags} tags of 1-{ExampleFiles.MaxTag} characters")));
        }

        if (input.Sql?.Length > ExampleFiles.MaxSql)
        {
            fields.Add(new("sql", string.Create(CultureInfo.InvariantCulture, $"at most {ExampleFiles.MaxSql} characters")));
        }

        if (example)
        {
            if (string.IsNullOrWhiteSpace(input.Sql))
            {
                fields.Add(new("sql", "is required for the target example"));
            }

            if (input.ExpectedTier is not (null or 3))
            {
                fields.Add(new("expectedTier", "must be 3 for the target example"));
            }

            if (input.SpecJson is not null)
            {
                fields.Add(new("spec", "is for the target golden only"));
            }
        }
        else
        {
            if (input.ExpectedTier is not (1 or 2 or 3))
            {
                fields.Add(new("expectedTier", "must be 1, 2 or 3"));
            }

            if (string.IsNullOrWhiteSpace(input.Sql) == (input.SpecJson is null))
            {
                fields.Add(new("sql", "give either sql or spec"));
            }
        }

        return fields;
    }

    private FeedbackItem ItemOf(SqlDataReader reader)
    {
        var tenantId = reader.GetGuid(1);
        var status = Text(reader, 5);
        return new(
            reader.GetGuid(0),
            tenants.TryGetById(tenantId, out var entry) ? entry.Identifier : tenantId.ToString(),
            reader.GetString(2),
            reader.GetString(3),
            reader.GetString(4),
            status == "New" ? Open : status,
            Text(reader, 6),
            Text(reader, 7) is { } note ? Redactor.MaskText(note) : null,
            Text(reader, 8) is { } comment ? Redactor.MaskText(comment) : null,
            Utc(reader, 9),
            Text(reader, 10),
            reader.IsDBNull(11) ? null : Utc(reader, 11));
    }

    private static Promotion PromotionOf(SqlDataReader reader)
    {
        var payload = JsonSerializer.Deserialize<PromotionPayload>(reader.GetString(4), Json)!;
        return new(
            reader.GetGuid(0),
            reader.GetGuid(1),
            reader.GetString(2),
            reader.GetString(3),
            payload.Question,
            payload.Sql,
            payload.Spec,
            payload.ExpectedTier,
            payload.Language,
            payload.Tags,
            reader.GetString(5),
            Utc(reader, 6),
            reader.IsDBNull(7) ? null : Utc(reader, 7),
            Text(reader, 8),
            reader.IsDBNull(9) ? null : Utc(reader, 9));
    }

    private async Task AuditAsync(string type, Actor actor, FeedbackItem feedback, Dictionary<string, object?> payload)
    {
        payload["feedbackId"] = feedback.FeedbackId;
        payload["actorType"] = ActorTypeOf(actor);
        payload["osUser"] = actor.OsUser;
        await audit.WriteEventAsync(
            new(type, actor.Name, AuditOutcome.Succeeded)
            {
                TenantId = tenants.TryResolve(feedback.TenantId, out var entry) ? entry.TenantId : Guid.TryParse(feedback.TenantId, out var id) ? id : null,
                OriginRunId = feedback.RunId,
                Payload = payload,
            },
            CancellationToken.None);
    }

    private static string ActorTypeOf(Actor actor) => actor.Type switch { ActorType.Cli => "cli", ActorType.AdminApi => "adminApi", _ => "system" };

    private static void AddOptionalTime(SqlCommand command, string name, DateTimeOffset? value) =>
        command.Parameters.Add(new SqlParameter(name, SqlDbType.DateTime2) { Scale = 3, Value = (object?)value?.UtcDateTime ?? DBNull.Value });

    private static string? Text(SqlDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    private static DateTimeOffset Utc(SqlDataReader reader, int ordinal) => new(DateTime.SpecifyKind(reader.GetDateTime(ordinal), DateTimeKind.Utc));

    private static string Cut(string text, int length) => text.Length <= length ? text : text[..length];

    private static async Task<T> TranslateAsync<T>(Func<Task<T>> action)
    {
        try
        {
            return await action();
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

    private static void CheckActor(Actor actor)
    {
        var rules = new TenantRules();
        rules.Actor(actor);
        rules.ThrowIfInvalid();
    }

    private static TenantAdminException Invalid(string field, string message) =>
        new(TenantAdminError.ValidationFailed, "Nothing was changed.") { Fields = [new(field, message)] };

    private static TenantAdminException NotFound() => new(TenantAdminError.NotFound, "There is no feedback with this id.");

    /// <summary><c>promotion.payload_json</c>.</summary>
    private sealed record PromotionPayload(string Question, string? Sql, string? Spec, int? ExpectedTier, string Language, IReadOnlyList<string> Tags, string RunId);
}
