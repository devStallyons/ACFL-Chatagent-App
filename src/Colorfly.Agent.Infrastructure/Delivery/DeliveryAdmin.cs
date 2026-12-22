using Colorfly.Agent.Core.Delivery;
using Colorfly.Agent.Core.Jobs;
using Colorfly.Agent.Core.Schedules;
using Colorfly.Agent.Core.Tenancy;
using Colorfly.Agent.Infrastructure.Runs;
using Microsoft.Extensions.Options;

namespace Colorfly.Agent.Infrastructure.Delivery;

/// <summary>The templates of the platform number: submit, sync and resume (FR-DLV-007, FR-DLV-014).</summary>
internal sealed class WhatsAppTemplates(
    DeliveryStore store, DeliveryData data, IWhatsAppClient client, DeliveryEvents events, ISchedulePauses schedules, DeliveryClock clock)
{
    /// <summary>Sends every template of the registry file to Meta for approval.</summary>
    /// <returns>Name and language of each submitted template.</returns>
    public async Task<IReadOnlyList<string>> SubmitAsync(string? name, CancellationToken ct)
    {
        var submitted = new List<string>();
        foreach (var template in data.Templates.Templates.Where(template => name is null || template.Name == name))
        {
            foreach (var language in template.Body.Keys)
            {
                var id = await client.CreateTemplateAsync(TemplateMessages.SubmissionOf(template, language), ct);
                await store.SetTemplateAsync(template.Name, language, "PENDING", template.Category, id, clock.GetUtcNow(), ct);
                submitted.Add($"{template.Name}/{language}");
            }
        }

        return submitted;
    }

    /// <summary>Reads the status of the templates of the registry file from Meta; a backstop for missed webhooks.</summary>
    /// <returns>The templates that were paused by this sync.</returns>
    public async Task<IReadOnlyList<string>> SyncAsync(CancellationToken ct)
    {
        var known = data.Templates.Templates.Select(template => template.Name).ToHashSet(StringComparer.Ordinal);
        var paused = new List<string>();
        foreach (var template in await client.ListTemplatesAsync(ct))
        {
            if (!known.Contains(template.Name))
            {
                continue;
            }

            var language = template.Language.Split('_')[0];
            if (await store.SetTemplateAsync(template.Name, language, template.Status, template.Category, template.Id, clock.GetUtcNow(), ct) > 0)
            {
                paused.Add($"{template.Name}/{language}");
                await events.AuditAsync("template.paused", null, "sync", null, new()
                {
                    ["template"] = template.Name, ["status"] = template.Status, ["category"] = template.Category,
                }, ct);
                await events.AlertAsync("whatsapp.template_paused", Guid.Empty, $"Template {template.Name} is {template.Status} {template.Category}.", ct);
            }
        }

        if (paused.Count > 0)
        {
            await schedules.PauseForAsync(PauseCause.TemplatePaused, Guid.Empty, null, ct); // E11 §3.5
        }

        return paused;
    }

    /// <summary>
    /// Clears <c>paused</c> after a review; refused while Meta does not show APPROVED and UTILITY (BR-DLV-E10-28). The
    /// WhatsApp schedules paused for it resume (E11 §3.5).
    /// </summary>
    public async Task<int> ResumeAsync(string name, CancellationToken ct)
    {
        var resumed = await store.ResumeTemplateAsync(name, ct);
        if (resumed > 0)
        {
            await schedules.ResumeForAsync(PauseCause.TemplatePaused, Guid.Empty, null, ct);
        }

        return resumed;
    }
}

/// <summary>
/// Contacts and deliveries as the admin CLI and the admin API change them (E14 §3.8 owns contact CRUD; E10 §6 reads the
/// table and records STOP). Both surfaces call these methods, so they give the same rows and audit events (IR-009). Wrong
/// input throws <see cref="TenantAdminException"/> with the field; methods on one contact return false for a contact the
/// tenant does not have.
/// </summary>
internal sealed partial class DeliveryAdmin(
    DeliveryStore store,
    DeliveryKeys keys,
    IDeliveryQueue queue,
    DeliveryEvents events,
    WhatsAppTemplates templates,
    DeliveryClock clock,
    IScheduleUnsubscriber schedules) : IContactAdmin
{
    /// <summary>The methods of verification (E14 §3.8 step 2): out-of-band OTP, an admin who checked it, or single sign-on.</summary>
    public static readonly IReadOnlyList<string> VerifyMethods = ["otp", "admin_attested", "sso"];

    public const int MaxEvidence = 500;

    public WhatsAppTemplates Templates => templates;

    /// <summary>
    /// A new contact, Unverified (E14 §3.8 step 1). Refused: an address that is not one plain email address, a WhatsApp
    /// number other than <c>+91</c> and 10 digits [ASSUMPTION of E14 §3.8 1b], and a duplicate (same tenant, user, channel
    /// and address). A deleted contact with the address comes back as new.
    /// </summary>
    /// <exception cref="TenantAdminException">VALIDATION_FAILED with the field.</exception>
    public async Task<ContactRow> AddContactAsync(Guid tenantId, string userId, string channel, string address, string actor, CancellationToken ct)
    {
        var errors = new List<FieldError>();
        if (string.IsNullOrWhiteSpace(userId) || !Core.Tenancy.UserCodes.IsValid(userId))
        {
            errors.Add(new("userId", "must have 1 to 64 characters A-Z, a-z, 0-9 or . _ : / -"));
        }

        if (!Channels.IsKnown(channel))
        {
            errors.Add(new("channel", "must be email or whatsapp"));
        }

        var normal = Channels.IsKnown(channel) ? NormalOf(channel, address, errors) : null;
        if (errors.Count > 0)
        {
            throw Invalid([.. errors]);
        }

        var hash = keys.HashOf(normal!);
        if (await store.FindContactAsync(tenantId, userId, channel, hash, ct) is { Status: not ContactStates.Deleted })
        {
            throw Invalid(new FieldError("address", "duplicate"));
        }

        var contact = await store.AddContactAsync(tenantId, userId, channel, keys.Protect(normal!), hash, Addresses.Mask(channel, normal!), actor, clock.GetUtcNow(), ct);
        await events.AuditAsync("contact.added", tenantId, actor, null, new() { ["contactId"] = ContactRefs.Of(contact.Id), ["channel"] = channel, ["recipientMasked"] = contact.Masked }, ct);
        return contact;
    }

    public Task<bool> VerifyAsync(Guid tenantId, Guid contactId, string method, string actor, CancellationToken ct) =>
        VerifyAsync(tenantId, contactId, method, null, actor, ct);

    /// <summary>Records the verification (E14 §3.8 step 2); an email contact is Active then, a WhatsApp one after the opt-in too.</summary>
    /// <exception cref="TenantAdminException">An unknown method, or evidence over 500 characters.</exception>
    public async Task<bool> VerifyAsync(Guid tenantId, Guid contactId, string method, string? evidence, string actor, CancellationToken ct)
    {
        var errors = new List<FieldError>();
        if (!VerifyMethods.Contains(method, StringComparer.Ordinal))
        {
            errors.Add(new("method", $"must be one of {string.Join(", ", VerifyMethods)}"));
        }

        if (evidence is { Length: > MaxEvidence })
        {
            errors.Add(new("evidence", $"must have at most {MaxEvidence} characters"));
        }

        return errors.Count > 0
            ? throw Invalid([.. errors])
            : await ChangeAsync(tenantId, contactId, actor, "contact.verified",
                store.UpdateContactAsync(contactId, tenantId, clock.GetUtcNow(), new ContactUpdate(VerifyMethod: method, VerifyEvidence: evidence, VerifiedBy: actor), ct), ct);
    }

    /// <param name="tenantId">Tenant of the contact.</param>
    /// <param name="contactId">The contact.</param>
    /// <param name="source">Evidence, for example <c>admin_cli:ops-1:signed_form</c> (BR-DLV-E10-10).</param>
    /// <param name="wording">Version of the consent text the person agreed to.</param>
    /// <param name="actor">Who records it.</param>
    /// <param name="ct">Cancels the call.</param>
    public Task<bool> OptInAsync(Guid tenantId, Guid contactId, string source, string wording, string actor, CancellationToken ct) =>
        OptInAsync(tenantId, contactId, source, wording, null, actor, ct);

    /// <summary>The opt-in record of a WhatsApp contact (E14 §3.8 step 2: <c>{at, source}</c>).</summary>
    /// <param name="tenantId">Tenant of the contact.</param>
    /// <param name="contactId">The contact.</param>
    /// <param name="source">Evidence, 1-100 characters.</param>
    /// <param name="wording">Version of the consent text, at most 20 characters; null when not known.</param>
    /// <param name="at">When the person consented; null for now. Not in the future.</param>
    /// <param name="actor">Who records it.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <exception cref="TenantAdminException">A wrong field.</exception>
    public async Task<bool> OptInAsync(Guid tenantId, Guid contactId, string source, string? wording, DateTimeOffset? at, string actor, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var errors = new List<FieldError>();
        if (string.IsNullOrWhiteSpace(source) || source.Length > 100)
        {
            errors.Add(new("source", "must have 1 to 100 characters"));
        }

        if (wording is { Length: 0 or > 20 })
        {
            errors.Add(new("wording", "must have 1 to 20 characters"));
        }

        if (at > now.AddMinutes(5))
        {
            errors.Add(new("at", "must not be in the future"));
        }

        if (errors.Count > 0)
        {
            throw Invalid([.. errors]);
        }

        return await ChangeAsync(tenantId, contactId, actor, "contact.opted_in",
            store.UpdateContactAsync(contactId, tenantId, now, new ContactUpdate(OptInSource: source, OptInWording: wording, OptInAt: at), ct), ct);
    }

    /// <summary>
    /// The opt-out by an admin (E14 §3.8 step 5): OptedOut at once, and every WhatsApp schedule of the contact Stopped
    /// (<c>opted_out</c>, E11), as after a STOP.
    /// </summary>
    public async Task<bool> OptOutAsync(Guid tenantId, Guid contactId, string actor, CancellationToken ct)
    {
        if (!await ChangeAsync(tenantId, contactId, actor, "contact.opted_out", store.UpdateContactAsync(contactId, tenantId, clock.GetUtcNow(), optOutSource: "admin", ct: ct), ct))
        {
            return false;
        }

        await schedules.StopWhatsAppAsync(tenantId, contactId, ct);
        return true;
    }

    /// <summary>Disables a contact, or enables it again: then it is Unverified until it is verified again (E14 §8.2).</summary>
    public async Task<bool> SetStatusAsync(Guid tenantId, Guid contactId, bool active, string actor, CancellationToken ct) =>
        await ChangeAsync(tenantId, contactId, actor, active ? "contact.enabled" : "contact.disabled",
            store.UpdateContactAsync(contactId, tenantId, clock.GetUtcNow(), status: active ? "Active" : "Inactive", ct: ct), ct);

    /// <summary>A new address: Unverified again (E14 §8.2). Same checks as <see cref="AddContactAsync"/>.</summary>
    /// <exception cref="TenantAdminException">A wrong address, or one the user has already.</exception>
    public async Task<bool> ChangeAddressAsync(Guid tenantId, Guid contactId, string address, string actor, CancellationToken ct)
    {
        if (await GetContactAsync(tenantId, contactId, ct) is not { Status: not ContactStates.Deleted } contact)
        {
            return false;
        }

        var errors = new List<FieldError>();
        var normal = NormalOf(contact.Channel, address, errors);
        if (errors.Count > 0)
        {
            throw Invalid([.. errors]);
        }

        var masked = Addresses.Mask(contact.Channel, normal!);
        if (!await store.ChangeAddressAsync(contactId, tenantId, keys.Protect(normal!), keys.HashOf(normal!), masked, clock.GetUtcNow(), ct))
        {
            throw Invalid(new FieldError("address", "duplicate"));
        }

        await events.AuditAsync("contact.address_changed", tenantId, actor, null, new() { ["contactId"] = ContactRefs.Of(contactId), ["recipientMasked"] = masked }, ct);
        return true;
    }

    /// <summary>Soft delete: Deleted, and the address ciphertext removed (E14 §8.2).</summary>
    public async Task<bool> DeleteContactAsync(Guid tenantId, Guid contactId, string actor, CancellationToken ct) =>
        await ChangeAsync(tenantId, contactId, actor, "contact.deleted", store.DeleteContactAsync(contactId, tenantId, clock.GetUtcNow(), ct), ct);

    /// <summary>One contact of the tenant; null for one of another tenant.</summary>
    public async Task<ContactRow?> GetContactAsync(Guid tenantId, Guid contactId, CancellationToken ct) =>
        await store.GetContactAsync(AgentDbScope.Tenant(tenantId), contactId, ct) is { } contact && contact.TenantId == tenantId ? contact : null;

    public Task<IReadOnlyList<ContactRow>> ListContactsAsync(Guid tenantId, string? userId, CancellationToken ct) => store.ListContactsAsync(tenantId, userId, ct);

    /// <summary>The view of the admin surfaces.</summary>
    public static ContactInfo InfoOf(ContactRow contact)
    {
        ArgumentNullException.ThrowIfNull(contact);
        return new(ContactRefs.Of(contact.Id), contact.UserId, contact.Channel, contact.Masked, contact.State, contact.VerifiedAt, contact.OptInAt, contact.OptOutAt, contact.CreatedAt);
    }

    async Task<ContactInfo> IContactAdmin.AddContactAsync(Guid tenantId, string userId, string channel, string address, string actor, CancellationToken ct) =>
        InfoOf(await AddContactAsync(tenantId, userId, channel, address, actor, ct));

    async Task<IReadOnlyList<ContactInfo>> IContactAdmin.ListAsync(Guid tenantId, string? userId, CancellationToken ct) =>
        [.. (await ListContactsAsync(tenantId, userId, ct)).Select(InfoOf)];

    async Task<ContactInfo?> IContactAdmin.FindAsync(Guid tenantId, Guid contactId, CancellationToken ct) =>
        await GetContactAsync(tenantId, contactId, ct) is { } contact ? InfoOf(contact) : null;

    public Task<IReadOnlyList<DeliveryRow>> ListDeliveriesAsync(Guid tenantId, string? status, DateTimeOffset? since, CancellationToken ct) =>
        store.ListDeliveriesAsync(tenantId, status, since, ct);

    /// <summary>A new attempt of a failed delivery (<c>deliveries retry</c>); null for any other status.</summary>
    public async Task<DeliveryRow?> RetryAsync(Guid deliveryId, string actor, CancellationToken ct)
    {
        if (await store.RetryAsync(SystemJob.AdminDelivery, deliveryId, clock.GetUtcNow(), ct) is not { } retry)
        {
            return null;
        }

        queue.Enqueue(retry.Id);
        await events.AuditAsync("delivery.retried", retry.TenantId, actor, null, new() { ["deliveryId"] = retry.Id, ["retryOf"] = deliveryId }, ct);
        return retry;
    }

    private async Task<bool> ChangeAsync(Guid tenantId, Guid contactId, string actor, string type, Task<bool> change, CancellationToken ct)
    {
        if (!await change)
        {
            return false;
        }

        await events.AuditAsync(type, tenantId, actor, null, new() { ["contactId"] = ContactRefs.Of(contactId) }, ct);
        return true;
    }

    /// <summary>The form that is stored; null with an error for an address that the admin surfaces refuse.</summary>
    private static string? NormalOf(string channel, string? address, List<FieldError> errors)
    {
        var normal = channel == Channels.WhatsApp
            ? (address is not null && IndianMobile().IsMatch(address) ? address : null)
            : Addresses.NormalizeEmail(address);
        if (normal is null)
        {
            errors.Add(new("address", channel == Channels.WhatsApp ? "must be +91 and 10 digits (E.164)" : "is not a valid email address"));
        }

        return normal;
    }

    private static TenantAdminException Invalid(params FieldError[] fields) => new(TenantAdminError.ValidationFailed, "Nothing was changed.") { Fields = fields };

    [System.Text.RegularExpressions.GeneratedRegex(@"^\+91[0-9]{10}$", System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex IndianMobile();
}
