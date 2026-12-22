using Colorfly.Agent.Core.Admin;
using Colorfly.Agent.Core.Delivery;
using Colorfly.Agent.Core.Tenancy;

namespace Colorfly.Agent.Api.Admin;

/// <summary>
/// The contacts of a tenant (E14 §3.8, §8.2): the same <see cref="IContactAdmin"/> as <c>colorfly-admin contacts ...</c>.
/// Addresses appear masked only; the audit row names the contact, never its address.
/// </summary>
internal static class AdminContactEndpoints
{
    private const string Area = "contact";
    private const string One = "/tenants/{identifier}/contacts/{contactId}";

    public static void MapAdminContacts(this RouteGroupBuilder admin)
    {
        admin.MapGet("/tenants/{identifier}/contacts", ListAsync)
            .AdminAction(Area, "list", "List the contacts of a tenant, masked and paged")
            .Produces<AdminPage<ContactInfo>>()
            .AdminErrors(400, 404, 409, 503);
        admin.MapPost("/tenants/{identifier}/contacts", AddAsync)
            .AdminAction(Area, "create", "Add an email address or WhatsApp number of a user; it starts Unverified")
            .Accepts<AddContactInput>("application/json")
            .Produces<ContactInfo>(StatusCodes.Status201Created)
            .AdminErrors(400, 404, 409, 503);
        admin.MapPatch(One, UpdateAsync)
            .AdminAction(Area, "update", "Disable or enable a contact, or give it a new address; both make it Unverified again")
            .Accepts<UpdateContactInput>("application/json")
            .Produces<ContactInfo>()
            .AdminErrors(400, 404, 409, 503);
        admin.MapDelete(One, DeleteAsync)
            .AdminAction(Area, "delete", "Delete a contact: its address is erased")
            .Produces(StatusCodes.Status204NoContent)
            .AdminErrors(404, 409, 503);
        admin.MapPost($"{One}/verify", VerifyAsync)
            .AdminAction(Area, "verify", "Record the out-of-band check of an address")
            .Accepts<VerifyInput>("application/json")
            .Produces<ContactInfo>()
            .AdminErrors(400, 404, 409, 503);
        admin.MapPost($"{One}/opt-in", OptInAsync)
            .AdminAction(Area, "opt_in", "Record the WhatsApp consent of the user, with its source")
            .Accepts<OptInInput>("application/json")
            .Produces<ContactInfo>()
            .AdminErrors(400, 404, 409, 503);
        admin.MapPost($"{One}/opt-out", OptOutAsync)
            .AdminAction(Area, "opt_out", "Withdraw the WhatsApp consent; the WhatsApp schedules of the contact stop")
            .Produces<ContactInfo>()
            .AdminErrors(404, 409, 503);
    }

    private static async Task<IResult> ListAsync(HttpContext http, IContactAdmin contacts, string identifier, string? userId, string? page, string? pageSize)
    {
        if (AdminResults.Paging(page, pageSize, out var number, out var size) is { } error)
        {
            return AdminResults.Error(error);
        }

        var tenant = await AdminTenantScope.EnabledAsync(http, identifier);
        var all = await contacts.ListAsync(tenant.TenantId, string.IsNullOrEmpty(userId) ? null : userId, http.RequestAborted);
        return AdminResults.Ok(AdminPaging.Of(all, number, size));
    }

    private static async Task<IResult> AddAsync(HttpContext http, IContactAdmin contacts, string identifier)
    {
        var (input, error) = await AdminResults.ReadAsync<AddContactInput>(http.Request);
        if (error is not null)
        {
            return AdminResults.Error(error);
        }

        var tenant = await AdminTenantScope.EnabledAsync(http, identifier);
        var contact = await contacts.AddContactAsync(tenant.TenantId, input!.UserId ?? "", input.Channel ?? "", input.Address ?? "", Actor(http), http.RequestAborted);
        http.GetAdminAudit().Target["contactId"] = contact.ContactId;
        http.Response.Headers.Location = $"{AdminPipeline.Prefix}/tenants/{identifier}/contacts/{contact.ContactId}";
        return AdminResults.Ok(contact, StatusCodes.Status201Created);
    }

    private static async Task<IResult> UpdateAsync(HttpContext http, IContactAdmin contacts, string identifier, string contactId)
    {
        var (input, error) = await AdminResults.ReadAsync<UpdateContactInput>(http.Request);
        if (error is not null)
        {
            return AdminResults.Error(error);
        }

        bool? active = input!.Status switch
        {
            null => null,
            ContactStates.Disabled => false,
            ContactStates.Active or ContactStates.Unverified => true,
            _ => throw Invalid("status", "must be Disabled, or Active to enable the contact again (it is then Unverified until verified)"),
        };
        if (active is null && input.Address is null)
        {
            throw Invalid("body", "give status, address or both");
        }

        var changed = new List<string>();
        var (tenant, id) = await ContactAsync(http, identifier, contactId);
        if (input.Address is not null)
        {
            Require(await contacts.ChangeAddressAsync(tenant, id, input.Address, Actor(http), http.RequestAborted));
            changed.Add("address");
        }

        if (active is { } enable)
        {
            Require(await contacts.SetStatusAsync(tenant, id, enable, Actor(http), http.RequestAborted));
            changed.Add("status");
        }

        http.GetAdminAudit().ChangedFields = changed;
        return await ShowAsync(http, contacts, tenant, id);
    }

    private static async Task<IResult> DeleteAsync(HttpContext http, IContactAdmin contacts, string identifier, string contactId)
    {
        var (tenant, id) = await ContactAsync(http, identifier, contactId);
        Require(await contacts.DeleteContactAsync(tenant, id, Actor(http), http.RequestAborted));
        return Results.NoContent();
    }

    private static async Task<IResult> VerifyAsync(HttpContext http, IContactAdmin contacts, string identifier, string contactId)
    {
        var (input, error) = await AdminResults.ReadAsync<VerifyInput>(http.Request);
        if (error is not null)
        {
            return AdminResults.Error(error);
        }

        var (tenant, id) = await ContactAsync(http, identifier, contactId);
        Require(await contacts.VerifyAsync(tenant, id, input!.Method ?? "", input.Evidence, Actor(http), http.RequestAborted));
        return await ShowAsync(http, contacts, tenant, id);
    }

    private static async Task<IResult> OptInAsync(HttpContext http, IContactAdmin contacts, string identifier, string contactId)
    {
        var (input, error) = await AdminResults.ReadAsync<OptInInput>(http.Request);
        if (error is not null)
        {
            return AdminResults.Error(error);
        }

        var (tenant, id) = await ContactAsync(http, identifier, contactId);
        Require(await contacts.OptInAsync(tenant, id, input!.Source ?? "", input.Wording, input.At, Actor(http), http.RequestAborted));
        return await ShowAsync(http, contacts, tenant, id);
    }

    private static async Task<IResult> OptOutAsync(HttpContext http, IContactAdmin contacts, string identifier, string contactId)
    {
        var (tenant, id) = await ContactAsync(http, identifier, contactId);
        Require(await contacts.OptOutAsync(tenant, id, Actor(http), http.RequestAborted));
        return await ShowAsync(http, contacts, tenant, id);
    }

    /// <summary>The tenant and the contact of the path; 404 for an id that no contact can have.</summary>
    private static async Task<(Guid Tenant, Guid Contact)> ContactAsync(HttpContext http, string identifier, string contactId)
    {
        var tenant = await AdminTenantScope.EnabledAsync(http, identifier);
        http.GetAdminAudit().Target["contactId"] = contactId;
        return ContactRefs.TryParse(contactId, out var id) ? (tenant.TenantId, id) : throw NotFound();
    }

    private static async Task<IResult> ShowAsync(HttpContext http, IContactAdmin contacts, Guid tenant, Guid id) =>
        AdminResults.Ok(await contacts.FindAsync(tenant, id, http.RequestAborted) ?? throw NotFound());

    private static void Require(bool found)
    {
        if (!found)
        {
            throw NotFound();
        }
    }

    private static string Actor(HttpContext http) => http.GetAdminCaller().Name;

    private static TenantAdminException NotFound() => new(TenantAdminError.NotFound, "The tenant has no contact with this id.");

    private static TenantAdminException Invalid(string field, string issue) =>
        new(TenantAdminError.ValidationFailed, "Nothing was changed.") { Fields = [new(field, issue)] };
}

internal sealed record AddContactInput(string? UserId, string? Channel, string? Address);

/// <param name="Status"><c>Disabled</c>; or <c>Active</c> to enable a disabled contact again, which makes it Unverified.</param>
/// <param name="Address">A new address: the contact is Unverified until it is verified again.</param>
internal sealed record UpdateContactInput(string? Status, string? Address);

/// <param name="Method"><c>otp</c>, <c>admin_attested</c> or <c>sso</c>.</param>
/// <param name="Evidence">What was checked, up to 500 characters.</param>
internal sealed record VerifyInput(string? Method, string? Evidence);

/// <param name="At">When the user gave consent; now when left out.</param>
/// <param name="Source">Where the consent was given, for example <c>signed_form</c>.</param>
/// <param name="Wording">Version of the consent text the user saw.</param>
internal sealed record OptInInput(DateTimeOffset? At, string? Source, string? Wording);
