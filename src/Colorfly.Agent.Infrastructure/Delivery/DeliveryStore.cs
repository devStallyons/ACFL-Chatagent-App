using System.Data;
using Colorfly.Agent.Core.Delivery;
using Colorfly.Agent.Core.Jobs;
using Colorfly.Agent.Infrastructure.Runs;
using Microsoft.Data.SqlClient;
using static Colorfly.Agent.Infrastructure.Runs.AgentDatabase;

namespace Colorfly.Agent.Infrastructure.Delivery;

/// <summary>A contact with what the checks need; the address stays encrypted.</summary>
internal sealed record ContactRow(
    Guid Id, Guid TenantId, string UserId, string Channel, byte[]? AddressEnc, byte[] AddressHash, string Masked, DateTimeOffset? VerifiedAt,
    DateTimeOffset? OptInAt, DateTimeOffset? OptOutAt, string? OptOutSource, string Status, DateTimeOffset? SuppressedAt, DateTimeOffset CreatedAt)
{
    public bool IsUsable => Status == "Active" && VerifiedAt is not null;

    public bool IsOptedIn => OptIn.IsValid(OptInAt, OptOutAt, SuppressedAt);

    /// <summary>
    /// The state of E14 §8.2, from the columns of E10: Deleted; Disabled (E10 Inactive); OptedOut (WhatsApp with an opt-out or
    /// a STOP and no opt-in after it); Active (verified, and for WhatsApp opted in); else Unverified.
    /// </summary>
    public string State => Status switch
    {
        ContactStates.Deleted => ContactStates.Deleted,
        "Inactive" => ContactStates.Disabled,
        _ when Channel == Channels.WhatsApp && !IsOptedIn && (OptOutAt is not null || SuppressedAt is not null) => ContactStates.OptedOut,
        _ when VerifiedAt is not null && (Channel == Channels.Email || IsOptedIn) => ContactStates.Active,
        _ => ContactStates.Unverified,
    };
}

internal sealed record ConfirmationRow(
    string Id, Guid TenantId, string UserId, string Role, string? RunId, string? ThreadId, string Kind, string PayloadJson, string Status,
    string? ResultJson, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt);

internal sealed record DeliveryRow(
    Guid Id, Guid TenantId, string UserId, string? RunId, Guid? ScheduleId, Guid? ScheduleRunId, string? ConfirmationId, string Channel,
    Guid ContactId, string RecipientMasked, string? FileId, string Mode, string? TemplateName, string? TemplateLanguage, string Language,
    string ContentJson, DeliveryStatus Status, string? StatusReason, string Provider, string? ProviderMsgId, string? MediaId,
    DateTimeOffset? MediaUploadedAt, int Attempts, bool AmbiguousRetry, string IdempotencyKey, string? LastErrorCode, DateTimeOffset CreatedAt);

/// <param name="Status">Status of the template at Meta, for example <c>APPROVED</c>.</param>
internal sealed record TemplateRow(string Name, string Language, string Category, string Status, bool Paused, string? PausedReason)
{
    public bool IsUsable => Status == "APPROVED" && Category == "UTILITY" && !Paused;
}

/// <summary>A new delivery; its key makes a second insert return the first row.</summary>
internal sealed record NewDelivery(
    Guid TenantId, string UserId, string? RunId, Guid? ScheduleId, Guid? ScheduleRunId, string? ConfirmationId, string Channel, Guid ContactId,
    string RecipientMasked, string? FileId, string Mode, string? TemplateName, string? TemplateLanguage, string Language, string ContentJson,
    DeliveryStatus Status, string? StatusReason, string Provider, string IdempotencyKey);

/// <summary>The tables of E10 in the agent database (migration 0017).</summary>
internal sealed class DeliveryStore(AgentDatabase database)
{
    /// <summary>A Queued delivery, or a RetryScheduled one past its time, whose job has not run in this time is queued again.</summary>
    internal static readonly TimeSpan RequeueAfter = TimeSpan.FromMinutes(5);

    /// <summary>
    /// A Sending delivery unchanged for this time has lost its attempt (the instance stopped, or the result could not be
    /// written). Far above the longest send: an upload of 60 s and a send of 10 s, or 30 s of SMTP or SES.
    /// </summary>
    internal static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(15);

    private const string DeliveryColumns =
        "delivery_id, tenant_id, user_id, run_id, schedule_id, schedule_run_id, confirmation_id, channel, contact_id, recipient_masked, file_id, mode, "
        + "template_name, template_language, language, content_json, status, status_reason, provider, provider_msg_id, media_id, media_uploaded_at, "
        + "attempts, ambiguous_retry, idempotency_key, last_error_code, created_at";

    private const string ContactColumns =
        "c.contact_id, c.tenant_id, c.user_id, c.channel, c.address_enc, c.address_hash, c.address_masked, c.verified_at, c.opt_in_at, c.opt_out_at, "
        + "c.opt_out_source, c.status, s.suppressed_at, c.created_at";

    // ---- Contacts ----

    public async Task<ContactRow> AddContactAsync(
        Guid tenantId, string userId, string channel, byte[] encrypted, byte[] hash, string masked, string actor, DateTimeOffset now, CancellationToken ct)
    {
        await database.UseAsync(
            tenantId,
            async connection =>
            {
                await using var command = Sql(connection, null,
                    """
                    MERGE app.contact WITH (HOLDLOCK) AS t
                    USING (SELECT @tenant AS tenant_id, @user AS user_id, @channel AS channel, @hash AS address_hash) AS s
                        ON t.tenant_id = s.tenant_id AND t.user_id = s.user_id AND t.channel = s.channel AND t.address_hash = s.address_hash
                    WHEN MATCHED AND t.status = 'Deleted' THEN UPDATE SET status = 'Active', address_enc = @enc, address_masked = @masked,
                        verified_at = NULL, verify_method = NULL, verify_evidence = NULL, verified_by = NULL, opt_in_at = NULL, opt_in_source = NULL,
                        opt_in_wording_version = NULL, opt_out_at = NULL, opt_out_source = NULL, deleted_at = NULL, created_by = @actor, updated_at = @now
                    WHEN NOT MATCHED THEN INSERT (contact_id, tenant_id, user_id, channel, address_enc, address_hash, address_masked, status, created_at, created_by, updated_at)
                        VALUES (@id, @tenant, @user, @channel, @enc, @hash, @masked, 'Active', @now, @actor, @now);
                    """);
                Guid(command, "@id", System.Guid.NewGuid());
                Guid(command, "@tenant", tenantId);
                AddText(command, "@user", 128, userId);
                AddAnsi(command, "@channel", 10, channel);
                command.Parameters.Add("@enc", SqlDbType.VarBinary, 512).Value = encrypted;
                command.Parameters.Add("@hash", SqlDbType.Binary, 32).Value = hash;
                AddText(command, "@masked", 64, masked);
                AddText(command, "@actor", 128, actor);
                AddTime(command, "@now", now);
                return await command.ExecuteNonQueryAsync(ct);
            },
            ct);
        return await FindContactAsync(tenantId, userId, channel, hash, ct) ?? throw new InvalidOperationException("The contact was not stored.");
    }

    public Task<ContactRow?> FindContactAsync(Guid tenantId, string userId, string channel, byte[] hash, CancellationToken ct) => ReadContactAsync(
        AgentDbScope.Tenant(tenantId), "WHERE c.tenant_id = @tenant AND c.user_id = @user AND c.channel = @channel AND c.address_hash = @hash", tenantId, userId, channel, hash, null, ct);

    /// <summary>The newest contact of the user for the channel; an active and verified one first.</summary>
    public Task<ContactRow?> FindSelfAsync(Guid tenantId, string userId, string channel, CancellationToken ct) => ReadContactAsync(
        AgentDbScope.Tenant(tenantId), "WHERE c.tenant_id = @tenant AND c.user_id = @user AND c.channel = @channel", tenantId, userId, channel, null, null, ct);

    public Task<ContactRow?> GetContactAsync(AgentDbScope scope, Guid contactId, CancellationToken ct) => ReadContactAsync(scope, "WHERE c.contact_id = @id", null, null, null, null, contactId, ct);

    public async Task<IReadOnlyList<ContactRow>> ListContactsAsync(Guid tenantId, string? userId, CancellationToken ct) =>
        await ReadContactsAsync(AgentDbScope.Tenant(tenantId), "WHERE c.tenant_id = @tenant AND (@user IS NULL OR c.user_id = @user)", tenantId, userId, null, null, null, ct);

    /// <summary>
    /// Sets verified, opt-in, status or opt-out of a contact; null leaves a field as it is. A deleted contact is not changed.
    /// Enabling a disabled contact clears its verification (E14 §8.2: Disabled, re-enable, Unverified).
    /// </summary>
    public Task<bool> UpdateContactAsync(
        Guid contactId, Guid tenantId, DateTimeOffset now, string? verifyMethod = null, (string Source, string Wording)? optIn = null,
        string? optOutSource = null, string? status = null, CancellationToken ct = default) =>
        UpdateContactAsync(contactId, tenantId, now, new ContactUpdate(verifyMethod, null, null, optIn?.Source, optIn?.Wording, null, optOutSource, status), ct);

    /// <inheritdoc cref="UpdateContactAsync(Guid, Guid, DateTimeOffset, string?, (string Source, string Wording)?, string?, string?, CancellationToken)"/>
    public Task<bool> UpdateContactAsync(Guid contactId, Guid tenantId, DateTimeOffset now, ContactUpdate update, CancellationToken ct) => database.UseAsync(
        tenantId,
        async connection =>
        {
            await using var command = Sql(connection, null,
                """
                UPDATE app.contact SET
                    verified_at = CASE WHEN @verify IS NOT NULL THEN @now WHEN @status = 'Active' AND status = 'Inactive' THEN NULL ELSE verified_at END,
                    verify_method = CASE WHEN @verify IS NOT NULL THEN @verify WHEN @status = 'Active' AND status = 'Inactive' THEN NULL ELSE verify_method END,
                    verify_evidence = CASE WHEN @verify IS NOT NULL THEN @evidence WHEN @status = 'Active' AND status = 'Inactive' THEN NULL ELSE verify_evidence END,
                    verified_by = CASE WHEN @verify IS NOT NULL THEN @verifiedBy WHEN @status = 'Active' AND status = 'Inactive' THEN NULL ELSE verified_by END,
                    opt_in_at = CASE WHEN @optInSource IS NULL THEN opt_in_at ELSE ISNULL(@optInAt, @now) END,
                    opt_in_source = ISNULL(@optInSource, opt_in_source),
                    opt_in_wording_version = CASE WHEN @optInSource IS NULL THEN opt_in_wording_version ELSE @wording END,
                    opt_out_at = CASE WHEN @optOut IS NULL THEN opt_out_at ELSE @now END,
                    opt_out_source = ISNULL(@optOut, opt_out_source),
                    status = ISNULL(@status, status),
                    updated_at = @now
                WHERE contact_id = @id AND tenant_id = @tenant AND status <> 'Deleted';
                """);
            Guid(command, "@id", contactId);
            Guid(command, "@tenant", tenantId);
            AddTime(command, "@now", now);
            AddAnsi(command, "@verify", 20, update.VerifyMethod);
            AddText(command, "@evidence", 500, update.VerifyEvidence);
            AddText(command, "@verifiedBy", 128, update.VerifiedBy);
            AddText(command, "@optInSource", 100, update.OptInSource);
            AddAnsi(command, "@wording", 20, update.OptInWording);
            command.Parameters.Add(new SqlParameter("@optInAt", SqlDbType.DateTime2) { Scale = 3, Value = (object?)update.OptInAt?.UtcDateTime ?? DBNull.Value });
            AddAnsi(command, "@optOut", 20, update.OptOutSource);
            AddAnsi(command, "@status", 10, update.Status);
            return await command.ExecuteNonQueryAsync(ct) > 0;
        },
        ct);

    /// <summary>
    /// A new address for a contact (E14 §8.2: address change, Unverified): verification, opt-in and opt-out start again.
    /// False when the tenant has no such contact, it is deleted, or the user has the address on the channel already.
    /// </summary>
    public Task<bool> ChangeAddressAsync(Guid contactId, Guid tenantId, byte[] encrypted, byte[] hash, string masked, DateTimeOffset now, CancellationToken ct) => database.UseAsync(
        tenantId,
        async connection =>
        {
            await using var command = Sql(connection, null,
                """
                UPDATE c SET address_enc = @enc, address_hash = @hash, address_masked = @masked,
                    verified_at = NULL, verify_method = NULL, verify_evidence = NULL, verified_by = NULL,
                    opt_in_at = NULL, opt_in_source = NULL, opt_in_wording_version = NULL, opt_out_at = NULL, opt_out_source = NULL, updated_at = @now
                FROM app.contact AS c
                WHERE c.contact_id = @id AND c.tenant_id = @tenant AND c.status <> 'Deleted'
                  AND NOT EXISTS (SELECT 1 FROM app.contact AS o WITH (UPDLOCK, HOLDLOCK)
                                  WHERE o.tenant_id = c.tenant_id AND o.user_id = c.user_id AND o.channel = c.channel AND o.address_hash = @hash);
                """);
            Guid(command, "@id", contactId);
            Guid(command, "@tenant", tenantId);
            command.Parameters.Add("@enc", SqlDbType.VarBinary, 512).Value = encrypted;
            command.Parameters.Add("@hash", SqlDbType.Binary, 32).Value = hash;
            AddText(command, "@masked", 64, masked);
            AddTime(command, "@now", now);
            return await command.ExecuteNonQueryAsync(ct) > 0;
        },
        ct);

    /// <summary>
    /// Soft delete (E14 §3.8 step 6, §8.2): status Deleted and the address ciphertext removed. The masked form and the hash
    /// stay, so that STOP still finds the number and the same address can be added again. False when there is nothing to delete.
    /// </summary>
    public Task<bool> DeleteContactAsync(Guid contactId, Guid tenantId, DateTimeOffset now, CancellationToken ct) => database.UseAsync(
        tenantId,
        async connection =>
        {
            await using var command = Sql(connection, null,
                """
                UPDATE app.contact SET status = 'Deleted', address_enc = NULL, deleted_at = @now, updated_at = @now
                WHERE contact_id = @id AND tenant_id = @tenant AND status <> 'Deleted';
                """);
            Guid(command, "@id", contactId);
            Guid(command, "@tenant", tenantId);
            AddTime(command, "@now", now);
            return await command.ExecuteNonQueryAsync(ct) > 0;
        },
        ct);

    /// <summary>
    /// STOP from a number (BR-DLV-E10-12, -13): opts out every contact with that hash in every tenant, or stores a global
    /// suppression when there is none; cancels its waiting WhatsApp deliveries. One transaction.
    /// </summary>
    /// <returns>The contacts that were opted out, and the deliveries that were cancelled.</returns>
    public Task<(List<(Guid Tenant, Guid Contact)> Contacts, List<(Guid Delivery, Guid Tenant, DeliveryStatus From)> Cancelled)> OptOutAsync(
        SystemJob job, byte[] hash, string source, DateTimeOffset now, CancellationToken ct) => database.UseForJobAsync(job,
        async connection =>
        {
            await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
            var contacts = new List<(Guid, Guid)>();
            await using (var command = Sql(connection, transaction,
                """
                UPDATE app.contact SET opt_out_at = @now, opt_out_source = @source, updated_at = @now
                OUTPUT inserted.tenant_id, inserted.contact_id
                WHERE address_hash = @hash AND channel = 'whatsapp';
                MERGE app.wa_suppression WITH (HOLDLOCK) AS t USING (SELECT @hash AS phone_hash) AS s ON t.phone_hash = s.phone_hash
                WHEN MATCHED THEN UPDATE SET suppressed_at = @now, source = @source
                WHEN NOT MATCHED THEN INSERT (phone_hash, suppressed_at, source) VALUES (@hash, @now, @source);
                """))
            {
                command.Parameters.Add("@hash", SqlDbType.Binary, 32).Value = hash;
                AddAnsi(command, "@source", 20, source);
                AddTime(command, "@now", now);
                await using var reader = await command.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    contacts.Add((reader.GetGuid(0), reader.GetGuid(1)));
                }
            }

            var cancelled = new List<(Guid, Guid, DeliveryStatus)>();
            await using (var command = Sql(connection, transaction,
                """
                UPDATE d SET status = 'Cancelled', status_reason = 'OPTED_OUT', updated_at = @now, next_attempt_at = NULL
                OUTPUT inserted.delivery_id, inserted.tenant_id, deleted.status
                FROM app.delivery AS d JOIN app.contact AS c ON c.contact_id = d.contact_id
                WHERE c.address_hash = @hash AND d.channel = 'whatsapp' AND d.status IN ('Queued', 'RetryScheduled');
                """))
            {
                command.Parameters.Add("@hash", SqlDbType.Binary, 32).Value = hash;
                AddTime(command, "@now", now);
                await using var reader = await command.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    cancelled.Add((reader.GetGuid(0), reader.GetGuid(1), Enum.Parse<DeliveryStatus>(reader.GetString(2))));
                }
            }

            foreach (var (id, _, from) in cancelled)
            {
                await AddEventAsync(connection, transaction, id, from, DeliveryStatus.Cancelled, "webhook", "OPTED_OUT", now, ct);
            }

            await transaction.CommitAsync(ct);
            return (contacts, cancelled);
        },
        ct);

    // ---- Confirmations ----

    public Task InsertConfirmationAsync(ConfirmationRow row, CancellationToken ct) => database.UseAsync(
        row.TenantId,
        async connection =>
        {
            await using var command = Sql(connection, null,
                """
                INSERT INTO app.confirmation (confirmation_id, tenant_id, user_id, role, run_id, thread_id, kind, payload_json, status, created_at, expires_at)
                VALUES (@id, @tenant, @user, @role, @run, @thread, @kind, @payload, 'Pending', @created, @expires);
                """);
            AddAnsi(command, "@id", 30, row.Id);
            Guid(command, "@tenant", row.TenantId);
            AddText(command, "@user", 128, row.UserId);
            AddAnsi(command, "@role", 16, row.Role);
            AddText(command, "@run", 64, row.RunId);
            AddText(command, "@thread", 64, row.ThreadId);
            AddAnsi(command, "@kind", 16, row.Kind);
            AddText(command, "@payload", -1, row.PayloadJson);
            AddTime(command, "@created", row.CreatedAt);
            AddTime(command, "@expires", row.ExpiresAt);
            return await command.ExecuteNonQueryAsync(ct);
        },
        ct);

    /// <summary>A confirmation of the user; null for one of anybody else.</summary>
    public Task<ConfirmationRow?> GetConfirmationAsync(Guid tenantId, string userId, string id, CancellationToken ct) => database.UseAsync(
        tenantId,
        connection => ReadConfirmationAsync(connection, null, tenantId, userId, id, ct), ct);

    /// <summary>Pending → Rejected or Expired. False when it was not pending any more.</summary>
    public Task<bool> CloseConfirmationAsync(Guid tenantId, string id, string status, DateTimeOffset now, CancellationToken ct) => database.UseAsync(tenantId,
        async connection =>
        {
            await using var command = Sql(connection, null,
                "UPDATE app.confirmation SET status = @status, decided_at = @now WHERE confirmation_id = @id AND status = 'Pending';");
            AddAnsi(command, "@id", 30, id);
            AddAnsi(command, "@status", 10, status);
            AddTime(command, "@now", now);
            return await command.ExecuteNonQueryAsync(ct) > 0;
        },
        ct);

    /// <summary>
    /// The approval in one transaction: the confirmation becomes Approved and the delivery is inserted, or nothing happens
    /// because another request was faster. Then the stored outcome is read.
    /// </summary>
    /// <returns>The new delivery; null when the confirmation was not pending any more.</returns>
    public Task<DeliveryRow?> ApproveAsync(string confirmationId, NewDelivery delivery, string resultJson, DateTimeOffset now, CancellationToken ct) =>
        database.UseAsync(
            delivery.TenantId,
            async connection =>
            {
                await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
                await using (var command = Sql(connection, transaction,
                    "UPDATE app.confirmation SET status = 'Approved', decided_at = @now, result_json = @result WHERE confirmation_id = @id AND status = 'Pending' AND expires_at > @now;"))
                {
                    AddAnsi(command, "@id", 30, confirmationId);
                    AddText(command, "@result", -1, resultJson);
                    AddTime(command, "@now", now);
                    if (await command.ExecuteNonQueryAsync(ct) == 0)
                    {
                        await transaction.RollbackAsync(ct);
                        return null;
                    }
                }

                var id = await InsertDeliveryAsync(connection, transaction, delivery, now, ct);
                await transaction.CommitAsync(ct);
                return await ReadDeliveryAsync(connection, null, "delivery_id = @id", id, null, ct);
            },
            ct);

    public Task<int> ExpireConfirmationsAsync(SystemJob job, DateTimeOffset now, CancellationToken ct) => database.UseForJobAsync(job,
        async connection =>
        {
            await using var command = Sql(connection, null,
                "UPDATE TOP (1000) app.confirmation SET status = 'Expired', decided_at = @now WHERE status = 'Pending' AND expires_at <= @now;");
            AddTime(command, "@now", now);
            return await command.ExecuteNonQueryAsync(ct);
        },
        ct);

    // ---- Deliveries ----

    /// <summary>Inserts a delivery unless one with the key exists; gives the row either way, and whether it is new.</summary>
    public Task<(DeliveryRow Delivery, bool Created)> InsertDeliveryAsync(NewDelivery delivery, DateTimeOffset now, CancellationToken ct) => database.UseAsync(
        delivery.TenantId,
        async connection =>
        {
            if (await ReadDeliveryAsync(connection, null, "idempotency_key = @key", null, delivery.IdempotencyKey, ct) is { } existing)
            {
                return (existing, false);
            }

            await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
            var id = await InsertDeliveryAsync(connection, transaction, delivery, now, ct); // a duplicate key repeats the whole work
            await transaction.CommitAsync(ct);
            return ((await ReadDeliveryAsync(connection, null, "delivery_id = @id", id, null, ct))!, true);
        },
        ct);

    public Task<DeliveryRow?> GetDeliveryAsync(SystemJob job, Guid id, CancellationToken ct) => database.UseForJobAsync(job,
        connection => ReadDeliveryAsync(connection, null, "delivery_id = @id", id, null, ct), ct);

    public Task<DeliveryRow?> FindByIdempotencyAsync(Guid tenantId, string key, CancellationToken ct) => database.UseAsync(tenantId,
        connection => ReadDeliveryAsync(connection, null, "idempotency_key = @key", null, key, ct), ct);

    /// <summary>The WhatsApp delivery of a wamid; an email never takes a status from the webhook (DR-0130, TC-DLV-047).</summary>
    public Task<DeliveryRow?> FindByProviderIdAsync(SystemJob job, string providerMsgId, CancellationToken ct) => database.UseForJobAsync(job,
        connection => ReadDeliveryAsync(connection, null, "provider_msg_id = @key AND channel = 'whatsapp'", null, providerMsgId, ct), ct);

    /// <summary>Whether a WhatsApp send has started since <paramref name="since"/> and has no wamid saved yet.</summary>
    public Task<bool> IsWhatsAppSendingAsync(SystemJob job, DateTimeOffset since, CancellationToken ct) => database.UseForJobAsync(job,
        async connection =>
        {
            await using var command = Sql(connection, null,
                """
                SELECT CASE WHEN EXISTS (
                    SELECT 1 FROM app.delivery WHERE status = 'Sending' AND channel = 'whatsapp' AND provider_msg_id IS NULL AND updated_at > @since)
                THEN 1 ELSE 0 END;
                """);
            AddTime(command, "@since", since);
            return (int)(await command.ExecuteScalarAsync(ct))! == 1;
        },
        ct);

    /// <summary>Deliveries of the IST day that count against the limits: all but failed and cancelled ones (BR-DLV-E10-07).</summary>
    public Task<(int User, int Tenant)> CountTodayAsync(Guid tenantId, string userId, DateTimeOffset dayStart, CancellationToken ct) => database.UseAsync(
        tenantId,
        async connection =>
        {
            await using var command = Sql(connection, null,
                """
                SELECT ISNULL(SUM(CASE WHEN user_id = @user THEN 1 ELSE 0 END), 0), COUNT(*)
                FROM app.delivery
                WHERE tenant_id = @tenant AND created_at >= @start AND status NOT IN ('Failed', 'Cancelled');
                """);
            Guid(command, "@tenant", tenantId);
            AddText(command, "@user", 128, userId);
            AddTime(command, "@start", dayStart);
            await using var reader = await command.ExecuteReaderAsync(ct);
            await reader.ReadAsync(ct);
            return (reader.GetInt32(0), reader.GetInt32(1));
        },
        ct);

    /// <summary>Queued or RetryScheduled → Sending for exactly one worker (BR-DLV-E10-63).</summary>
    public Task<bool> TryStartAsync(AgentDbScope scope, Guid id, int attempts, DateTimeOffset now, CancellationToken ct) => database.UseAsync(scope,
        async connection =>
        {
            await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
            DeliveryStatus from;
            await using (var command = Sql(connection, transaction,
                """
                UPDATE app.delivery SET status = 'Sending', attempts = attempts + 1, next_attempt_at = NULL, updated_at = @now
                OUTPUT deleted.status
                WHERE delivery_id = @id AND status IN ('Queued', 'RetryScheduled') AND attempts = @attempts;
                """))
            {
                Guid(command, "@id", id);
                AddInt(command, "@attempts", attempts);
                AddTime(command, "@now", now);
                if (await command.ExecuteScalarAsync(ct) is not string status)
                {
                    await transaction.RollbackAsync(ct);
                    return false;
                }

                from = Enum.Parse<DeliveryStatus>(status);
            }

            await AddEventAsync(connection, transaction, id, from, DeliveryStatus.Sending, "job", $"attempt {attempts + 1}", now, ct);
            await transaction.CommitAsync(ct);
            return true;
        },
        ct);

    /// <summary>
    /// Moves a delivery when its status is one of <paramref name="from"/>; writes the event in the same transaction.
    /// </summary>
    /// <returns>The status before, or null when the row was in none of them.</returns>
    public Task<DeliveryStatus?> MoveAsync(
        AgentDbScope scope, Guid id, DeliveryStatus[] from, DeliveryStatus to, string source, string? detail, DateTimeOffset now, DeliveryChange change, CancellationToken ct) =>
        database.UseAsync<DeliveryStatus?>(scope,
            async connection =>
            {
                await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
                DeliveryStatus before;
                await using (var command = Sql(connection, transaction,
                    """
                    UPDATE app.delivery SET
                        status = @to,
                        status_reason = ISNULL(@reason, status_reason),
                        provider_msg_id = ISNULL(@msg, provider_msg_id),
                        media_id = ISNULL(@media, media_id),
                        media_uploaded_at = ISNULL(@mediaAt, media_uploaded_at),
                        next_attempt_at = @next,
                        ambiguous_retry = CASE WHEN @ambiguous = 1 THEN 1 ELSE ambiguous_retry END,
                        last_error_code = ISNULL(@errorCode, last_error_code),
                        last_error_message = ISNULL(@errorMessage, last_error_message),
                        sent_at = CASE WHEN @to = 'Sent' AND sent_at IS NULL THEN @now ELSE sent_at END,
                        delivered_at = CASE WHEN @to IN ('Delivered', 'Read') AND delivered_at IS NULL THEN @now ELSE delivered_at END,
                        read_at = CASE WHEN @to = 'Read' AND read_at IS NULL THEN @now ELSE read_at END,
                        failed_at = CASE WHEN @to = 'Failed' THEN @now ELSE failed_at END,
                        updated_at = @now
                    OUTPUT deleted.status
                    WHERE delivery_id = @id AND status IN (SELECT value FROM STRING_SPLIT(@from, ',')) AND (@since IS NULL OR updated_at <= @since);
                    """))
                {
                    Guid(command, "@id", id);
                    AddAnsi(command, "@from", 200, string.Join(',', from));
                    AddAnsi(command, "@to", 16, to.ToString());
                    AddAnsi(command, "@reason", 40, change.Reason);
                    AddText(command, "@msg", 128, change.ProviderMsgId);
                    AddText(command, "@media", 64, change.MediaId);
                    Time(command, "@mediaAt", change.MediaUploadedAt);
                    Time(command, "@next", change.NextAttemptAt);
                    AddBit(command, "@ambiguous", change.Ambiguous);
                    AddAnsi(command, "@errorCode", 40, change.ErrorCode);
                    AddText(command, "@errorMessage", 500, change.ErrorMessage);
                    Time(command, "@since", change.UnchangedSince);
                    AddTime(command, "@now", now);
                    if (await command.ExecuteScalarAsync(ct) is not string status)
                    {
                        await transaction.RollbackAsync(ct);
                        return null;
                    }

                    before = Enum.Parse<DeliveryStatus>(status);
                }

                if (before != to)
                {
                    await AddEventAsync(connection, transaction, id, before, to, source, detail, now, ct);
                }

                await transaction.CommitAsync(ct);
                return before;
            },
            ct);

    /// <summary>
    /// Deliveries whose job is lost: Queued ones that have waited <see cref="RequeueAfter"/>, and RetryScheduled ones that
    /// are that much past their time (a lost job, an instance that stopped, a failed enqueue). Marks them, so that the next
    /// round gives them to the queue again only after another wait; a second job of a delivery finds it taken and ends.
    /// </summary>
    public Task<IReadOnlyList<Guid>> TakeWaitingAsync(SystemJob job, DateTimeOffset now, CancellationToken ct) => database.UseForJobAsync(job,
        async connection =>
        {
            await using var command = Sql(connection, null,
                """
                UPDATE TOP (500) app.delivery WITH (READPAST) SET updated_at = @now
                OUTPUT inserted.delivery_id
                WHERE (status = 'Queued' AND updated_at <= @requeue)
                   OR (status = 'RetryScheduled' AND next_attempt_at <= @requeue AND updated_at <= @requeue);
                """);
            AddTime(command, "@now", now);
            AddTime(command, "@requeue", now - RequeueAfter);
            var ids = new List<Guid>();
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                ids.Add(reader.GetGuid(0));
            }

            return (IReadOnlyList<Guid>)ids;
        },
        ct);

    /// <summary>Sending deliveries unchanged for <see cref="StaleAfter"/>: their attempt was cut off and its outcome is unknown.</summary>
    public Task<IReadOnlyList<DeliveryRow>> ListInterruptedAsync(SystemJob job, DateTimeOffset now, CancellationToken ct) => database.UseForJobAsync(job,
        async connection =>
        {
            await using var command = Sql(connection, null,
                $"SELECT TOP (500) {DeliveryColumns} FROM app.delivery WHERE status = 'Sending' AND updated_at <= @stale ORDER BY updated_at;");
            AddTime(command, "@stale", now - StaleAfter);
            var rows = new List<DeliveryRow>();
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                rows.Add(ReadDelivery(reader));
            }

            return (IReadOnlyList<DeliveryRow>)rows;
        },
        ct);

    /// <summary>Stores a media id of an upload while the delivery is Sending, so that a retry uses it again.</summary>
    public Task SetMediaAsync(AgentDbScope scope, Guid id, string mediaId, DateTimeOffset now, CancellationToken ct) => database.UseAsync(scope,
        async connection =>
        {
            await using var command = Sql(connection, null,
                "UPDATE app.delivery SET media_id = @media, media_uploaded_at = @now, updated_at = @now WHERE delivery_id = @id;");
            Guid(command, "@id", id);
            AddText(command, "@media", 64, mediaId);
            AddTime(command, "@now", now);
            return await command.ExecuteNonQueryAsync(ct);
        },
        ct);

    /// <summary>A failed delivery again: a new attempt with a new key (<c>deliveries retry</c>).</summary>
    public async Task<DeliveryRow?> RetryAsync(SystemJob job, Guid id, DateTimeOffset now, CancellationToken ct)
    {
        if (await GetDeliveryAsync(job, id, ct) is not { Status: DeliveryStatus.Failed } failed)
        {
            return null;
        }

        var key = $"{failed.IdempotencyKey.Split('#')[0]}#r{now.ToUnixTimeSeconds()}";
        var (row, _) = await InsertDeliveryAsync(
            new(failed.TenantId, failed.UserId, failed.RunId, failed.ScheduleId, failed.ScheduleRunId, failed.ConfirmationId, failed.Channel, failed.ContactId,
                failed.RecipientMasked, failed.FileId, failed.Mode, failed.TemplateName, failed.TemplateLanguage, failed.Language, failed.ContentJson,
                DeliveryStatus.Queued, null, failed.Provider, key.Length <= 80 ? key : key[^80..]),
            now,
            ct);
        return row;
    }

    public Task<IReadOnlyList<DeliveryRow>> ListDeliveriesAsync(Guid tenantId, string? status, DateTimeOffset? since, CancellationToken ct) => database.UseAsync(
        tenantId,
        async connection =>
        {
            await using var command = Sql(connection, null,
                $"SELECT TOP (500) {DeliveryColumns} FROM app.delivery WHERE tenant_id = @tenant AND (@status IS NULL OR status = @status) AND (@since IS NULL OR created_at >= @since) ORDER BY created_at DESC;");
            Guid(command, "@tenant", tenantId);
            AddAnsi(command, "@status", 16, status);
            Time(command, "@since", since);
            var rows = new List<DeliveryRow>();
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                rows.Add(ReadDelivery(reader));
            }

            return (IReadOnlyList<DeliveryRow>)rows;
        },
        ct);

    /// <summary>Distinct numbers that got a WhatsApp delivery in the last 24 hours, other than this one (BR-DLV-E10-25).</summary>
    public Task<int> CountRecentRecipientsAsync(SystemJob job, byte[] exceptHash, DateTimeOffset now, CancellationToken ct) => database.UseForJobAsync(job,
        async connection =>
        {
            await using var command = Sql(connection, null,
                """
                SELECT COUNT(DISTINCT c.address_hash) FROM app.delivery AS d JOIN app.contact AS c ON c.contact_id = d.contact_id
                WHERE d.channel = 'whatsapp' AND d.sent_at > DATEADD(hour, -24, @now) AND c.address_hash <> @hash;
                """);
            command.Parameters.Add("@hash", SqlDbType.Binary, 32).Value = exceptHash;
            AddTime(command, "@now", now);
            return (int)(await command.ExecuteScalarAsync(ct))!;
        },
        ct);

    public Task<IReadOnlyList<(DateTimeOffset At, string? From, string To, string Source, string? Detail)>> EventsOfAsync(Guid tenantId, Guid id, CancellationToken ct) => database.UseAsync(tenantId,
        async connection =>
        {
            await using var command = Sql(connection, null, "SELECT at, from_status, to_status, source, detail FROM app.delivery_event WHERE delivery_id = @id ORDER BY seq;");
            Guid(command, "@id", id);
            var events = new List<(DateTimeOffset, string?, string, string, string?)>();
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                events.Add((Utc(reader, 0)!.Value, reader.IsDBNull(1) ? null : reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetString(4)));
            }

            return (IReadOnlyList<(DateTimeOffset, string?, string, string, string?)>)events;
        },
        ct);

    // ---- Results and files ----

    /// <summary>A stored answer of the user: the handle given, or the newest of the thread for <c>last</c>.</summary>
    public Task<(string Handle, string RunId)?> FindResultAsync(Guid tenantId, string userId, string threadId, string? handle, DateTimeOffset now, CancellationToken ct) =>
        database.UseAsync<(string, string)?>(
            tenantId,
            async connection =>
            {
                await using var command = Sql(connection, null,
                    """
                    SELECT TOP (1) handle, run_id FROM app.result_set
                    WHERE tenant_id = @tenant AND user_id = @user AND answer_json IS NOT NULL AND expires_at > @now
                      AND ((@handle IS NULL AND thread_id = @thread) OR handle = @handle)
                    ORDER BY created_at DESC;
                    """);
                Guid(command, "@tenant", tenantId);
                AddText(command, "@user", 128, userId);
                AddText(command, "@thread", 64, threadId);
                AddAnsi(command, "@handle", 30, handle);
                AddTime(command, "@now", now);
                await using var reader = await command.ExecuteReaderAsync(ct);
                return await reader.ReadAsync(ct) ? (reader.GetString(0), reader.GetString(1)) : null;
            },
            ct);

    /// <summary>The checked text of the answer of a run, for the body of an email; null without one.</summary>
    public Task<string?> NarrativeOfAsync(Guid tenantId, string runId, CancellationToken ct) => database.UseAsync(
        tenantId,
        async connection =>
        {
            await using var command = Sql(connection, null,
                """
                SELECT STRING_AGG(CAST(p.display_text AS nvarchar(max)), N' ') WITHIN GROUP (ORDER BY p.part_no)
                FROM app.message AS m JOIN app.message_part AS p ON p.message_id = m.message_id
                WHERE m.run_id = @run AND m.tenant_id = @tenant AND m.role = 'assistant' AND m.status = 'complete' AND p.part_type = 'text';
                """);
            Guid(command, "@tenant", tenantId);
            AddText(command, "@run", 64, runId);
            return await command.ExecuteScalarAsync(ct) as string;
        },
        ct);

    public Task<FileRow?> GetFileAsync(AgentDbScope scope, string fileId, CancellationToken ct) => database.UseAsync(scope,
        async connection =>
        {
            await using var command = Sql(connection, null,
                """
                SELECT file_id, tenant_id, user_id, name, mime, format, ISNULL(size_bytes, 0), contains_pii, status, expires_at, link_revoked_at, storage_ref, ISNULL(row_count, 0), ISNULL(tier, 1)
                FROM app.[file] WHERE file_id = @id;
                """);
            AddAnsi(command, "@id", 30, fileId);
            await using var reader = await command.ExecuteReaderAsync(ct);
            return await reader.ReadAsync(ct)
                ? new FileRow(reader.GetString(0), reader.GetGuid(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetString(5),
                    reader.GetInt64(6), reader.GetBoolean(7), reader.GetString(8), Utc(reader, 9)!.Value, Utc(reader, 10), reader.GetString(11), reader.GetInt32(12),
                    reader.GetByte(13))
                : null;
        },
        ct);

    // ---- Notices ----

    /// <summary>Adds a part to the answer of a run, behind its other parts (a thread notice of E10).</summary>
    public Task<bool> AppendPartAsync(Guid tenantId, string runId, string name, string? text, string json, CancellationToken ct) => database.UseAsync(
        tenantId,
        async connection =>
        {
            await using var command = Sql(connection, null,
                """
                INSERT INTO app.message_part (message_id, tenant_id, part_no, part_type, name, llm_text, display_text, content_json)
                SELECT TOP (1) m.message_id, m.tenant_id,
                    ISNULL((SELECT MAX(p.part_no) FROM app.message_part AS p WITH (UPDLOCK, HOLDLOCK) WHERE p.message_id = m.message_id), 0) + 1,
                    'custom', @name, @text, @text, @json
                FROM app.message AS m
                WHERE m.run_id = @run AND m.tenant_id = @tenant AND m.role = 'assistant'
                ORDER BY m.seq DESC;
                """);
            Guid(command, "@tenant", tenantId);
            AddText(command, "@run", 64, runId);
            AddText(command, "@name", 64, name);
            AddText(command, "@text", -1, text);
            AddText(command, "@json", -1, json);
            return await command.ExecuteNonQueryAsync(ct) > 0;
        },
        ct);

    // ---- WhatsApp numbers and templates ----

    public Task TouchWindowAsync(byte[] hash, DateTimeOffset now, CancellationToken ct) => database.UseWithoutTenantAsync(
        async connection =>
        {
            await using var command = Sql(connection, null,
                """
                MERGE app.wa_window WITH (HOLDLOCK) AS t USING (SELECT @hash AS phone_hash) AS s ON t.phone_hash = s.phone_hash
                WHEN MATCHED THEN UPDATE SET last_inbound_at = @now
                WHEN NOT MATCHED THEN INSERT (phone_hash, last_inbound_at) VALUES (@hash, @now);
                """);
            command.Parameters.Add("@hash", SqlDbType.Binary, 32).Value = hash;
            AddTime(command, "@now", now);
            return await command.ExecuteNonQueryAsync(ct);
        },
        ct);

    /// <summary>When the 24-hour window of the number is open: the time of the last message of the user, else null.</summary>
    public Task<DateTimeOffset?> WindowOfAsync(byte[] hash, DateTimeOffset now, CancellationToken ct) => database.UseWithoutTenantAsync(
        async connection =>
        {
            await using var command = Sql(connection, null,
                "SELECT last_inbound_at FROM app.wa_window WHERE phone_hash = @hash AND last_inbound_at > DATEADD(hour, -24, @now);");
            command.Parameters.Add("@hash", SqlDbType.Binary, 32).Value = hash;
            AddTime(command, "@now", now);
            return await command.ExecuteScalarAsync(ct) is DateTime at ? (DateTimeOffset?)new DateTimeOffset(DateTime.SpecifyKind(at, DateTimeKind.Utc)) : null;
        },
        ct);

    /// <summary>Takes the one auto-reply of 24 hours for a number with an open window (BR-DLV-E10-16).</summary>
    public Task<bool> TryTakeAutoReplyAsync(byte[] hash, DateTimeOffset now, CancellationToken ct) => database.UseWithoutTenantAsync(
        async connection =>
        {
            await using var command = Sql(connection, null,
                """
                UPDATE app.wa_window SET last_auto_reply_at = @now
                WHERE phone_hash = @hash AND last_inbound_at > DATEADD(hour, -24, @now)
                  AND (last_auto_reply_at IS NULL OR last_auto_reply_at <= DATEADD(hour, -24, @now));
                """);
            command.Parameters.Add("@hash", SqlDbType.Binary, 32).Value = hash;
            AddTime(command, "@now", now);
            return await command.ExecuteNonQueryAsync(ct) > 0;
        },
        ct);

    public Task<TemplateRow?> GetTemplateAsync(string name, string language, CancellationToken ct) => database.UseWithoutTenantAsync(
        async connection =>
        {
            await using var command = Sql(connection, null,
                "SELECT name, language, category, status, paused, paused_reason FROM app.wa_template WHERE name = @name AND language = @language;");
            AddAnsi(command, "@name", 64, name);
            AddAnsi(command, "@language", 8, language);
            await using var reader = await command.ExecuteReaderAsync(ct);
            return await reader.ReadAsync(ct)
                ? new TemplateRow(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetBoolean(4), reader.IsDBNull(5) ? null : reader.GetString(5))
                : null;
        },
        ct);

    public Task<IReadOnlyList<TemplateRow>> ListTemplatesAsync(CancellationToken ct) => database.UseWithoutTenantAsync(
        async connection =>
        {
            await using var command = Sql(connection, null, "SELECT name, language, category, status, paused, paused_reason FROM app.wa_template ORDER BY name, language;");
            var rows = new List<TemplateRow>();
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                rows.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetBoolean(4), reader.IsDBNull(5) ? null : reader.GetString(5)));
            }

            return (IReadOnlyList<TemplateRow>)rows;
        },
        ct);

    /// <summary>
    /// Stores what Meta says of a template, for all its languages when <paramref name="language"/> is null. A category other
    /// than UTILITY, or the status PAUSED, DISABLED, REJECTED or PENDING_DELETION, pauses it (BR-DLV-E10-27); only
    /// <see cref="ResumeTemplateAsync"/> unpauses. PENDING (waiting for the first approval) is no pause: the template is
    /// not usable before it is APPROVED anyway (<see cref="TemplateRow.IsUsable"/>).
    /// </summary>
    /// <returns>The rows that were paused by this call.</returns>
    public Task<int> SetTemplateAsync(string name, string? language, string? status, string? category, string? metaId, DateTimeOffset now, CancellationToken ct) =>
        database.UseWithoutTenantAsync(
            async connection =>
            {
                await using var command = Sql(connection, null,
                    """
                    DECLARE @changes TABLE (was bit, now_paused bit);
                    IF @language IS NOT NULL AND NOT EXISTS (SELECT 1 FROM app.wa_template WHERE name = @name AND language = @language)
                        INSERT INTO app.wa_template (name, language, category, status, paused, meta_template_id, last_synced_at)
                        VALUES (@name, @language, ISNULL(@category, 'UTILITY'), ISNULL(@status, 'PENDING'), 0, @meta, @now);
                    UPDATE app.wa_template SET
                        status = ISNULL(@status, status),
                        category = ISNULL(@category, category),
                        meta_template_id = ISNULL(@meta, meta_template_id),
                        paused = CASE WHEN ISNULL(@status, status) IN ('PAUSED', 'DISABLED', 'REJECTED', 'PENDING_DELETION') OR ISNULL(@category, category) <> 'UTILITY' THEN 1 ELSE paused END,
                        paused_reason = CASE WHEN paused = 0 AND (ISNULL(@status, status) IN ('PAUSED', 'DISABLED', 'REJECTED', 'PENDING_DELETION') OR ISNULL(@category, category) <> 'UTILITY')
                            THEN LEFT(CONCAT(ISNULL(@status, status), ' ', ISNULL(@category, category)), 60) ELSE paused_reason END,
                        last_synced_at = @now
                    OUTPUT deleted.paused, inserted.paused INTO @changes
                    WHERE name = @name AND (@language IS NULL OR language = @language);
                    SELECT COUNT(*) FROM @changes WHERE was = 0 AND now_paused = 1;
                    """);
                AddAnsi(command, "@name", 64, name);
                AddAnsi(command, "@language", 8, language);
                AddAnsi(command, "@status", 20, status);
                AddAnsi(command, "@category", 20, category);
                AddAnsi(command, "@meta", 40, metaId);
                AddTime(command, "@now", now);
                return (int)(await command.ExecuteScalarAsync(ct))!;
            },
            ct);

    /// <summary>Pauses a template after a template error of a send.</summary>
    /// <returns>True when this call paused it, also when its row had to be made first.</returns>
    public Task<bool> PauseTemplateAsync(string name, string language, string reason, DateTimeOffset now, CancellationToken ct) => database.UseWithoutTenantAsync(
        async connection =>
        {
            await using var command = Sql(connection, null,
                """
                IF NOT EXISTS (SELECT 1 FROM app.wa_template WHERE name = @name AND language = @language)
                    INSERT INTO app.wa_template (name, language, category, status, paused, paused_reason, last_synced_at) VALUES (@name, @language, 'UTILITY', 'APPROVED', 0, NULL, @now);
                UPDATE app.wa_template SET paused = 1, paused_reason = @reason WHERE name = @name AND language = @language AND paused = 0;
                """);
            AddAnsi(command, "@name", 64, name);
            AddAnsi(command, "@language", 8, language);
            AddAnsi(command, "@reason", 60, reason);
            AddTime(command, "@now", now);
            return await command.ExecuteNonQueryAsync(ct) > 0; // the UPDATE changed a row: it was not paused before
        },
        ct);

    /// <summary>Clears <c>paused</c> of every language of a template that is APPROVED and UTILITY again (BR-DLV-E10-28).</summary>
    /// <returns>Languages resumed; 0 when a language is still not usable or the template is unknown.</returns>
    public Task<int> ResumeTemplateAsync(string name, CancellationToken ct) => database.UseWithoutTenantAsync(
        async connection =>
        {
            await using var command = Sql(connection, null,
                """
                IF EXISTS (SELECT 1 FROM app.wa_template WHERE name = @name AND (status <> 'APPROVED' OR category <> 'UTILITY'))
                    SELECT 0;
                ELSE
                BEGIN
                    UPDATE app.wa_template SET paused = 0, paused_reason = NULL WHERE name = @name;
                    SELECT @@ROWCOUNT;
                END
                """);
            AddAnsi(command, "@name", 64, name);
            return (int)(await command.ExecuteScalarAsync(ct))!;
        },
        ct);

    /// <summary>Notes an event of a webhook; false when it was seen before.</summary>
    public Task<bool> TryReceiveAsync(string eventKey, DateTimeOffset now, CancellationToken ct) => database.UseWithoutTenantAsync(
        async connection =>
        {
            await using var command = Sql(connection, null,
                "INSERT INTO app.webhook_receipt (event_key, received_at) SELECT @key, @now WHERE NOT EXISTS (SELECT 1 FROM app.webhook_receipt WITH (UPDLOCK, HOLDLOCK) WHERE event_key = @key);");
            AddAnsi(command, "@key", 200, eventKey.Length <= 200 ? eventKey : eventKey[..200]);
            AddTime(command, "@now", now);
            return await command.ExecuteNonQueryAsync(ct) > 0;
        },
        ct);

    /// <summary>Forgets a receipt, so that a retry of Meta is handled after a failure.</summary>
    public Task ForgetReceiptAsync(string eventKey, CancellationToken ct) => database.UseWithoutTenantAsync(
        async connection =>
        {
            await using var command = Sql(connection, null, "DELETE FROM app.webhook_receipt WHERE event_key = @key;");
            AddAnsi(command, "@key", 200, eventKey.Length <= 200 ? eventKey : eventKey[..200]);
            return await command.ExecuteNonQueryAsync(ct);
        },
        ct);

    /// <summary>Daily upkeep: receipts after 7 days, windows 30 days after the last message (E10 §6).</summary>
    public Task<int> CleanUpAsync(DateTimeOffset now, CancellationToken ct) => database.UseWithoutTenantAsync(
        async connection =>
        {
            await using var command = Sql(connection, null,
                """
                DELETE TOP (5000) FROM app.webhook_receipt WHERE received_at < DATEADD(day, -7, @now);
                DECLARE @receipts int = @@ROWCOUNT;
                DELETE TOP (5000) FROM app.wa_window WHERE last_inbound_at < DATEADD(day, -30, @now);
                SELECT @receipts + @@ROWCOUNT;
                """);
            AddTime(command, "@now", now);
            return (int)(await command.ExecuteScalarAsync(ct))!;
        },
        ct);

    /// <summary>Takes an alert of a rule and tenant unless one was sent in the last hour (BR-DLV-E10-64).</summary>
    /// <remarks>
    /// An alert of the platform (<see cref="System.Guid.Empty"/>: a template, the daily limit of the number) belongs to no tenant, so
    /// its row is written by the named job <see cref="SystemJob.PlatformAlerts"/>.
    /// </remarks>
    public Task<bool> TryAlertAsync(string rule, Guid tenantId, DateTimeOffset now, CancellationToken ct) => database.UseAsync(
        tenantId == System.Guid.Empty ? SystemJob.PlatformAlerts : AgentDbScope.Tenant(tenantId),
        async connection =>
        {
            await using var command = Sql(connection, null,
                """
                MERGE app.alert_state WITH (HOLDLOCK) AS t USING (SELECT @rule AS alert_rule, @tenant AS tenant_id) AS s
                    ON t.alert_rule = s.alert_rule AND t.tenant_id = s.tenant_id
                WHEN MATCHED AND t.last_sent_at <= DATEADD(hour, -1, @now) THEN UPDATE SET last_sent_at = @now, resolved_at = NULL
                WHEN NOT MATCHED THEN INSERT (alert_rule, tenant_id, firing_since, last_sent_at) VALUES (@rule, @tenant, @now, @now);
                """);
            AddAnsi(command, "@rule", 40, rule);
            Guid(command, "@tenant", tenantId);
            AddTime(command, "@now", now);
            return await command.ExecuteNonQueryAsync(ct) > 0;
        },
        ct);

    // ---- Helpers ----

    private static async Task<System.Guid> InsertDeliveryAsync(SqlConnection connection, SqlTransaction transaction, NewDelivery delivery, DateTimeOffset now, CancellationToken ct)
    {
        var id = System.Guid.NewGuid();
        await using (var command = Sql(connection, transaction,
            """
            INSERT INTO app.delivery (delivery_id, tenant_id, user_id, run_id, schedule_id, schedule_run_id, confirmation_id, channel, contact_id, recipient_masked,
                file_id, mode, template_name, template_language, language, content_json, status, status_reason, provider, idempotency_key, created_at, updated_at)
            VALUES (@id, @tenant, @user, @run, @schedule, @scheduleRun, @confirmation, @channel, @contact, @masked,
                @file, @mode, @template, @templateLanguage, @language, @content, @status, @reason, @provider, @key, @now, @now);
            """))
        {
            Guid(command, "@id", id);
            Guid(command, "@tenant", delivery.TenantId);
            AddText(command, "@user", 128, delivery.UserId);
            AddText(command, "@run", 64, delivery.RunId);
            Guid(command, "@schedule", delivery.ScheduleId);
            Guid(command, "@scheduleRun", delivery.ScheduleRunId);
            AddAnsi(command, "@confirmation", 30, delivery.ConfirmationId);
            AddAnsi(command, "@channel", 10, delivery.Channel);
            Guid(command, "@contact", delivery.ContactId);
            AddText(command, "@masked", 64, delivery.RecipientMasked);
            AddAnsi(command, "@file", 30, delivery.FileId);
            AddAnsi(command, "@mode", 16, delivery.Mode);
            AddAnsi(command, "@template", 64, delivery.TemplateName);
            AddAnsi(command, "@templateLanguage", 8, delivery.TemplateLanguage);
            AddAnsi(command, "@language", 8, delivery.Language);
            AddText(command, "@content", -1, delivery.ContentJson);
            AddAnsi(command, "@status", 16, delivery.Status.ToString());
            AddAnsi(command, "@reason", 40, delivery.StatusReason);
            AddAnsi(command, "@provider", 10, delivery.Provider);
            AddAnsi(command, "@key", 80, delivery.IdempotencyKey);
            AddTime(command, "@now", now);
            await command.ExecuteNonQueryAsync(ct);
        }

        await AddEventAsync(connection, transaction, id, null, delivery.Status, delivery.ScheduleRunId is null ? "api" : "job", delivery.StatusReason, now, ct);
        return id;
    }

    private static async Task AddEventAsync(
        SqlConnection connection, SqlTransaction transaction, System.Guid id, DeliveryStatus? from, DeliveryStatus to, string source, string? detail, DateTimeOffset now, CancellationToken ct)
    {
        await using var command = Sql(connection, transaction,
            """
            INSERT INTO app.delivery_event (delivery_id, tenant_id, seq, at, from_status, to_status, source, detail)
            SELECT @id, (SELECT tenant_id FROM app.delivery WHERE delivery_id = @id), ISNULL(MAX(seq), 0) + 1, @now, @from, @to, @source, @detail FROM app.delivery_event WITH (UPDLOCK, HOLDLOCK) WHERE delivery_id = @id;
            """);
        Guid(command, "@id", id);
        AddTime(command, "@now", now);
        AddAnsi(command, "@from", 16, from?.ToString());
        AddAnsi(command, "@to", 16, to.ToString());
        AddAnsi(command, "@source", 10, source);
        AddText(command, "@detail", 500, detail is null ? null : SafeError.Of(detail));
        await command.ExecuteNonQueryAsync(ct);
    }

    private async Task<ContactRow?> ReadContactAsync(AgentDbScope scope, string where, Guid? tenantId, string? userId, string? channel, byte[]? hash, Guid? id, CancellationToken ct) =>
        (await ReadContactsAsync(scope, where, tenantId, userId, channel, hash, id, ct)) is [var first, ..] ? first : null;

    private Task<IReadOnlyList<ContactRow>> ReadContactsAsync(AgentDbScope scope, string where, Guid? tenantId, string? userId, string? channel, byte[]? hash, Guid? id, CancellationToken ct) =>
        database.UseAsync(scope,
            async connection =>
            {
                await using var command = Sql(connection, null,
                    $"""
                    SELECT {ContactColumns}
                    FROM app.contact AS c LEFT JOIN app.wa_suppression AS s ON s.phone_hash = c.address_hash AND c.channel = 'whatsapp'
                    {where}
                    ORDER BY CASE WHEN c.status = 'Active' AND c.verified_at IS NOT NULL THEN 0 ELSE 1 END, c.created_at DESC;
                    """);
                Guid(command, "@tenant", tenantId);
                AddText(command, "@user", 128, userId);
                AddAnsi(command, "@channel", 10, channel);
                command.Parameters.Add("@hash", SqlDbType.Binary, 32).Value = (object?)hash ?? DBNull.Value;
                Guid(command, "@id", id);
                var rows = new List<ContactRow>();
                await using var reader = await command.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    rows.Add(new(
                        reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetString(3), reader.IsDBNull(4) ? null : (byte[])reader[4], (byte[])reader[5], reader.GetString(6),
                        Utc(reader, 7), Utc(reader, 8), Utc(reader, 9), reader.IsDBNull(10) ? null : reader.GetString(10), reader.GetString(11), Utc(reader, 12),
                        Utc(reader, 13)!.Value));
                }

                return (IReadOnlyList<ContactRow>)rows;
            },
            ct);

    private static async Task<ConfirmationRow?> ReadConfirmationAsync(SqlConnection connection, SqlTransaction? transaction, Guid tenantId, string userId, string id, CancellationToken ct)
    {
        await using var command = Sql(connection, transaction,
            """
            SELECT confirmation_id, tenant_id, user_id, role, run_id, thread_id, kind, payload_json, status, result_json, created_at, expires_at
            FROM app.confirmation WHERE confirmation_id = @id AND tenant_id = @tenant AND user_id = @user;
            """);
        AddAnsi(command, "@id", 30, id);
        Guid(command, "@tenant", tenantId);
        AddText(command, "@user", 128, userId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct)
            ? new ConfirmationRow(
                reader.GetString(0), reader.GetGuid(1), reader.GetString(2), reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5), reader.GetString(6), reader.GetString(7), reader.GetString(8),
                reader.IsDBNull(9) ? null : reader.GetString(9), Utc(reader, 10)!.Value, Utc(reader, 11)!.Value)
            : null;
    }

    private static async Task<DeliveryRow?> ReadDeliveryAsync(SqlConnection connection, SqlTransaction? transaction, string where, System.Guid? id, string? key, CancellationToken ct)
    {
        await using var command = Sql(connection, transaction, $"SELECT {DeliveryColumns} FROM app.delivery WHERE {where};");
        Guid(command, "@id", id);
        AddText(command, "@key", 128, key);
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? ReadDelivery(reader) : null;
    }

    private static DeliveryRow ReadDelivery(SqlDataReader reader) => new(
        reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), Text(reader, 3), reader.IsDBNull(4) ? null : reader.GetGuid(4),
        reader.IsDBNull(5) ? null : reader.GetGuid(5), Text(reader, 6), reader.GetString(7), reader.GetGuid(8), reader.GetString(9), Text(reader, 10),
        reader.GetString(11), Text(reader, 12), Text(reader, 13), reader.GetString(14), reader.GetString(15), Enum.Parse<DeliveryStatus>(reader.GetString(16)),
        Text(reader, 17), reader.GetString(18), Text(reader, 19), Text(reader, 20), Utc(reader, 21), reader.GetByte(22), reader.GetBoolean(23),
        reader.GetString(24), Text(reader, 25), Utc(reader, 26)!.Value);

    private static string? Text(SqlDataReader reader, int i) => reader.IsDBNull(i) ? null : reader.GetString(i);

    private static DateTimeOffset? Utc(SqlDataReader reader, int i) =>
        reader.IsDBNull(i) ? null : new DateTimeOffset(DateTime.SpecifyKind(reader.GetDateTime(i), DateTimeKind.Utc));

    private static void Guid(SqlCommand command, string name, System.Guid? value) =>
        command.Parameters.Add(name, SqlDbType.UniqueIdentifier).Value = (object?)value ?? DBNull.Value;

    private static void Time(SqlCommand command, string name, DateTimeOffset? value) =>
        command.Parameters.Add(new SqlParameter(name, SqlDbType.DateTime2) { Scale = 3, Value = (object?)value?.UtcDateTime ?? DBNull.Value });

    // Every caller passes a constant text or one built from constants.
#pragma warning disable CA2100
    private static SqlCommand Sql(SqlConnection connection, SqlTransaction? transaction, string sql) => new(sql, connection, transaction);
#pragma warning restore CA2100
}

/// <summary>A file of E09 as a delivery needs it.</summary>
internal sealed record FileRow(
    string Id, Guid TenantId, string UserId, string Name, string Mime, string Format, long Size, bool ContainsPii, string Status, DateTimeOffset ExpiresAt,
    DateTimeOffset? LinkRevokedAt, string StorageRef, int Rows, int Tier)
{
    public bool IsUsable(DateTimeOffset now) => Status == "Ready" && ExpiresAt > now && LinkRevokedAt is null;
}

/// <summary>What changes besides the status.</summary>
internal sealed record DeliveryChange
{
    public static DeliveryChange None { get; } = new();

    public string? Reason { get; init; }

    public string? ProviderMsgId { get; init; }

    public string? MediaId { get; init; }

    public DateTimeOffset? MediaUploadedAt { get; init; }

    public DateTimeOffset? NextAttemptAt { get; init; }

    public bool Ambiguous { get; init; }

    public string? ErrorCode { get; init; }

    public string? ErrorMessage { get; init; }

    /// <summary>Moves the row only when it has not changed after this time: the upkeep never takes a send that still runs.</summary>
    public DateTimeOffset? UnchangedSince { get; init; }
}

/// <summary>A change of the columns of a contact that <see cref="DeliveryStore.UpdateContactAsync(Guid, Guid, DateTimeOffset, ContactUpdate, CancellationToken)"/> makes; null leaves a column as it is.</summary>
/// <param name="VerifyMethod">Verified now with this method.</param>
/// <param name="VerifyEvidence">What the verification rests on, at most 500 characters (E14 §5.2).</param>
/// <param name="VerifiedBy">Who recorded it.</param>
/// <param name="OptInSource">Opt-in with this evidence.</param>
/// <param name="OptInWording">Version of the consent text.</param>
/// <param name="OptInAt">When the user consented; null for now.</param>
/// <param name="OptOutSource">Opt-out now, by this source.</param>
/// <param name="Status"><c>Active</c> or <c>Inactive</c>.</param>
internal sealed record ContactUpdate(
    string? VerifyMethod = null, string? VerifyEvidence = null, string? VerifiedBy = null, string? OptInSource = null, string? OptInWording = null,
    DateTimeOffset? OptInAt = null, string? OptOutSource = null, string? Status = null);
