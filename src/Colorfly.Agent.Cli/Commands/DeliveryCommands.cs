using System.CommandLine;
using System.Globalization;
using Colorfly.Agent.Core.Delivery;
using Colorfly.Agent.Core.Tenancy;
using Colorfly.Agent.Infrastructure.Delivery;
using Microsoft.Extensions.DependencyInjection;

namespace Colorfly.Agent.Cli.Commands;

/// <summary>
/// <c>contacts ...</c>, <c>deliveries ...</c> and <c>whatsapp templates ...</c> of E10. Addresses are typed by the operator and
/// shown back only masked.
/// </summary>
internal static class DeliveryCommands
{
    public static Command CreateContacts()
    {
        var add = Define("add", "Add an email address or WhatsApp number of a user", async (admin, tenant, result, ct) =>
        {
            var contact = await admin.AddContactAsync(
                tenant.TenantId, Text(result, "--user"), Text(result, "--channel"), Text(result, "--address"), CliServices.ActorOf(result).Name, ct);
            if (result.GetValue<string>("--verify") is { } method)
            {
                await admin.VerifyAsync(tenant.TenantId, contact.Id, method, result.GetValue<string>("--evidence"), CliServices.ActorOf(result).Name, ct);
            }

            await WriteAsync(result, (await admin.ListContactsAsync(tenant.TenantId, contact.UserId, ct)).First(row => row.Id == contact.Id));
            return ExitCodes.Ok;
        });
        add.Add(new Option<string>("--user") { Description = "User code, as the app sends it", Required = true });
        var channel = new Option<string>("--channel") { Description = "email or whatsapp", Required = true };
        channel.AcceptOnlyFromAmong(Channels.Email, Channels.WhatsApp);
        add.Add(channel);
        add.Add(new Option<string>("--address") { Description = "The email address, or the phone number with country code", Required = true });
        add.Add(Method("--verify", required: false));
        add.Add(Evidence());

        var verify = Change("verify", "Mark a contact as verified", (admin, tenant, id, result, ct) =>
            admin.VerifyAsync(tenant.TenantId, id, Text(result, "--method"), result.GetValue<string>("--evidence"), CliServices.ActorOf(result).Name, ct));
        verify.Add(Method("--method", required: true));
        verify.Add(Evidence());

        var optIn = Change("opt-in", "Record the WhatsApp consent of the user, with its evidence", (admin, tenant, id, result, ct) =>
            admin.OptInAsync(tenant.TenantId, id, Text(result, "--source"), Text(result, "--wording"), result.GetValue<DateTimeOffset?>("--at"), CliServices.ActorOf(result).Name, ct));
        optIn.Add(new Option<string>("--source") { Description = "Evidence, for example admin_cli:ops-1:signed_form", Required = true });
        optIn.Add(new Option<string>("--wording") { Description = "Version of the consent text, for example consent-v1", Required = true });
        optIn.Add(new Option<DateTimeOffset?>("--at") { Description = "When the user agreed (ISO 8601); default now" });

        var optOut = Change("opt-out", "Stop WhatsApp reports to a contact", (admin, tenant, id, result, ct) =>
            admin.OptOutAsync(tenant.TenantId, id, CliServices.ActorOf(result).Name, ct));
        var disable = Change("disable", "Deactivate a contact", (admin, tenant, id, result, ct) =>
            admin.SetStatusAsync(tenant.TenantId, id, active: false, CliServices.ActorOf(result).Name, ct));
        var enable = Change("enable", "Enable a contact again; it must be verified again", (admin, tenant, id, result, ct) =>
            admin.SetStatusAsync(tenant.TenantId, id, active: true, CliServices.ActorOf(result).Name, ct));

        var update = Change("update", "Give a contact a new address; it must be verified again", (admin, tenant, id, result, ct) =>
            admin.ChangeAddressAsync(tenant.TenantId, id, Text(result, "--address"), CliServices.ActorOf(result).Name, ct));
        update.Add(new Option<string>("--address") { Description = "The new email address, or WhatsApp number as +91 and 10 digits", Required = true });
        var delete = Change("delete", "Delete a contact: its address is erased", (admin, tenant, id, result, ct) =>
            admin.DeleteContactAsync(tenant.TenantId, id, CliServices.ActorOf(result).Name, ct));

        var list = Define("list", "List the contacts of a tenant, masked", async (admin, tenant, result, ct) =>
        {
            await OutputOf(result).WriteRowsAsync(
                await admin.ListContactsAsync(tenant.TenantId, result.GetValue<string>("--user"), ct),
                ["Contact", "User", "Channel", "Address", "Status", "Verified", "Opted in", "Opted out"],
                row => [ContactRefs.Of(row.Id), row.UserId, row.Channel, row.Masked, row.State, row.VerifiedAt, row.OptInAt, row.OptOutAt]);
            return ExitCodes.Ok;
        });
        list.Add(new Option<string>("--user") { Description = "Only the contacts of this user" });

        return Root("contacts", "Email addresses and WhatsApp numbers of users (E14 §3.8)", add, verify, optIn, optOut, disable, enable, update, delete, list);
    }

    public static Command CreateDeliveries()
    {
        var list = Define("list", "List the deliveries of a tenant", async (admin, tenant, result, ct) =>
        {
            DateTimeOffset? since = result.GetValue<string>("--since") is { } text
                ? DateTimeOffset.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal)
                : null;
            await OutputOf(result).WriteRowsAsync(
                await admin.ListDeliveriesAsync(tenant.TenantId, result.GetValue<string>("--status"), since, ct),
                ["Delivery", "User", "Channel", "Recipient", "Status", "Attempts", "Error", "Created"],
                row => [row.Id, row.UserId, row.Channel, row.RecipientMasked, row.Status, row.Attempts, row.LastErrorCode, row.CreatedAt]);
            return ExitCodes.Ok;
        });
        var status = new Option<string>("--status") { Description = "Only deliveries in this status" };
        status.AcceptOnlyFromAmong([.. Enum.GetNames<DeliveryStatus>()]);
        list.Add(status);
        list.Add(new Option<string>("--since") { Description = "Only deliveries created since this time (ISO 8601, UTC)" });

        var retry = Define("retry", "Send a failed delivery again, as a new attempt", async (admin, tenant, result, ct) =>
        {
            var id = result.GetValue<Guid>("deliveryId");
            var found = (await admin.ListDeliveriesAsync(tenant.TenantId, null, null, ct)).FirstOrDefault(row => row.Id == id);
            if (found is null)
            {
                await result.InvocationConfiguration.Error.WriteLineAsync("NOT_FOUND: no delivery of this tenant has this id.");
                return ExitCodes.NotFound;
            }

            // Failed only (E10 §5): any other status is refused, and nothing is queued.
            if (await admin.RetryAsync(id, CliServices.ActorOf(result).Name, ct) is not { } retried)
            {
                await result.InvocationConfiguration.Error.WriteLineAsync($"VALIDATION_FAILED: only a failed delivery can be retried; this one is {found.Status}.");
                return ExitCodes.ValidationFailed;
            }

            await result.InvocationConfiguration.Output.WriteLineAsync(string.Create(CultureInfo.InvariantCulture, $"Queued as delivery {retried.Id}."));
            return ExitCodes.Ok;
        });
        retry.Add(new Argument<Guid>("deliveryId") { Description = "The failed delivery" });

        return Root("deliveries", "Deliveries by email and WhatsApp (E10)", list, retry);
    }

    public static Command CreateWhatsApp()
    {
        var submit = Platform("submit", "Send the templates of config/whatsapp-templates.yaml to Meta for approval", async (templates, result, ct) =>
        {
            foreach (var line in await templates.SubmitAsync(result.GetValue<string>("--name"), ct))
            {
                await result.InvocationConfiguration.Output.WriteLineAsync($"Submitted {line}");
            }

            return ExitCodes.Ok;
        });
        submit.Add(new Option<string>("--name") { Description = "Only this template" });

        var sync = Platform("sync", "Read the status of the templates from Meta", async (templates, result, ct) =>
        {
            foreach (var line in await templates.SyncAsync(ct))
            {
                await result.InvocationConfiguration.Output.WriteLineAsync($"Paused {line}");
            }

            return ExitCodes.Ok;
        });

        var resume = Platform("resume", "Use a paused template again; refused while Meta does not show APPROVED and UTILITY", async (templates, result, ct) =>
        {
            var name = result.GetValue<string>("name") ?? "";
            if (await templates.ResumeAsync(name, ct) == 0)
            {
                await result.InvocationConfiguration.Error.WriteLineAsync("CONFLICT: the template is unknown, not paused, or not APPROVED and UTILITY at Meta.");
                return ExitCodes.Conflict;
            }

            await result.InvocationConfiguration.Output.WriteLineAsync($"Resumed {name}");
            return ExitCodes.Ok;
        });
        resume.Add(new Argument<string>("name") { Description = "Name of the template" });

        return new Command("whatsapp", "The WhatsApp number of the platform (E10)")
        {
            new Command("templates", "Message templates") { submit, sync, resume },
        };
    }

    private static Command Root(string name, string description, params Command[] commands)
    {
        var output = new Option<string>("--output") { Description = "table or json", Recursive = true, DefaultValueFactory = _ => "table" };
        output.AcceptOnlyFromAmong("table", "json");
        var root = new Command(name, description)
        {
            output,
            new Option<string>("--tenant") { Description = "Public identifier of the tenant (tn_...)", HelpName = "identifier", Recursive = true, Required = true },
            new Option<string>("--actor") { Description = $"Who makes the change, for the audit trail (or environment variable {CliServices.ActorEnv})", Recursive = true },
        };
        foreach (var command in commands)
        {
            root.Add(command);
        }

        return root;
    }

    private static Command Define(string name, string description, Func<DeliveryAdmin, TenantContext, ParseResult, CancellationToken, Task<int>> action)
    {
        var command = new Command(name, description);
        command.SetAction((result, ct) => RunAsync(result, services => action(services.GetRequiredService<DeliveryAdmin>(), CliServices.TenantOf(services, result), result, ct)));
        return command;
    }

    private static Command Change(string name, string description, Func<DeliveryAdmin, TenantContext, Guid, ParseResult, CancellationToken, Task<bool>> change)
    {
        var command = Define(name, description, async (admin, tenant, result, ct) =>
        {
            if (!ContactRefs.TryParse(result.GetValue<string>("contact"), out var id) || !await change(admin, tenant, id, result, ct))
            {
                await result.InvocationConfiguration.Error.WriteLineAsync("NOT_FOUND: the tenant has no such contact, or nothing was changed.");
                return ExitCodes.NotFound;
            }

            await WriteAsync(result, (await admin.ListContactsAsync(tenant.TenantId, null, ct)).First(row => row.Id == id));
            return ExitCodes.Ok;
        });
        command.Add(new Argument<string>("contact") { Description = "The contact (ct_...)" });
        return command;
    }

    private static Command Platform(string name, string description, Func<WhatsAppTemplates, ParseResult, CancellationToken, Task<int>> action)
    {
        var command = new Command(name, description);
        command.SetAction((result, ct) => RunAsync(result, services => action(services.GetRequiredService<DeliveryAdmin>().Templates, result, ct)));
        return command;
    }

    /// <summary>The services of <see cref="CliServices"/> with those of deliveries; a wrong address is a validation error.</summary>
    private static Task<int> RunAsync(ParseResult result, Func<IServiceProvider, Task<int>> action) => CliServices.RunAsync(
        result.InvocationConfiguration.Error,
        async services =>
        {
            try
            {
                return await action(services);
            }
            catch (ArgumentException ex)
            {
                await result.InvocationConfiguration.Error.WriteLineAsync($"VALIDATION_FAILED: {ex.Message}"); // our own text, never the address
                return ExitCodes.ValidationFailed;
            }
        },
        services => services.AddDeliveryAdministration(CliServices.Configuration()));

    private static Option<string> Evidence() => new("--evidence") { Description = "What the verification rests on, at most 500 characters" };

    private static Option<string> Method(string name, bool required)
    {
        var option = new Option<string>(name) { Description = "How the address was verified: otp, admin_attested or sso", Required = required };
        option.AcceptOnlyFromAmong("otp", "admin_attested", "sso");
        return option;
    }

    private static string Text(ParseResult result, string name) => result.GetValue<string>(name) ?? "";

    private static TenantOutput OutputOf(ParseResult result) => new(result.InvocationConfiguration.Output, result.GetValue<string>("--output") == "json");

    private static Task WriteAsync(ParseResult result, ContactRow contact) => OutputOf(result).WriteAsync(
        DeliveryAdmin.InfoOf(contact),
        [("Contact", ContactRefs.Of(contact.Id)), ("User", contact.UserId), ("Channel", contact.Channel), ("Address", contact.Masked), ("Status", contact.State),
            ("Verified", contact.VerifiedAt), ("Opted in", contact.OptInAt), ("Opted out", contact.OptOutAt)]);
}
