using System.CommandLine;
using System.Globalization;
using Colorfly.Agent.Core.Tenancy;
using Colorfly.Agent.Infrastructure.Configuration;
using Colorfly.Agent.Infrastructure.Tenancy;
using Colorfly.Agent.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Colorfly.Agent.Cli.Commands;

/// <summary>
/// <c>tenant ...</c> (E02 §5.2). Passwords, hashes and ciphertext never appear in the output; a secret appears once, in
/// the output of <c>add</c> and <c>rotate-secret</c>.
/// </summary>
internal static class TenantCommands
{
    private const string ActorEnv = "COLORFLY_ADMIN";
    private const string StoreSecret = "Store this secret now. It cannot be shown again.";

    // No option is marked as required: the rules of ITenantAdmin then name all missing fields at once.
    public static Command Create(TextReader? stdin)
    {
        var password = new PasswordInput(stdin);
        var add = Define("add", "Register a tenant and print its secret once", Call((admin, args, ct) => AddAsync(admin, args, password, ct)), identifier: false);
        AddConnectionOptions(add);
        add.Add(SkipTest("Register without a connection test; the tenant is then Disabled"));

        var update = Define("update", "Change the given fields of a tenant", Call((admin, args, ct) => UpdateAsync(admin, args, password, ct)));
        AddConnectionOptions(update);
        update.Add(new Option<decimal?>("--budget") { Description = "Monthly limit for the model calls in USD, 0-100000 (default 400)", HelpName = "usd" });
        update.Add(new Option<string>("--channels") { Description = "Delivery channels: email, whatsapp or email,whatsapp; empty for none (E10)" });
        var whatsAppMode = new Option<string>("--whatsapp-mode") { Description = "document (the file in the message) or link (a signed link for files without personal data)" };
        whatsAppMode.AcceptOnlyFromAmong("document", "link");
        update.Add(whatsAppMode);
        update.Add(new Option<bool?>("--whatsapp-allow-pii") { Description = "true keeps personal data in files sent by WhatsApp; false masks it" });
        update.Add(new Option<string>("--eval-snapshot") { Description = "Name of the frozen data in the database, which makes it a tenant for evaluations; empty to remove it", HelpName = "id" });
        update.Add(new Option<string[]>("--setting")
        {
            Description = $"A tenant setting as key=value; lists are comma-separated. Keys: {string.Join(", ", TenantSettingKeys.All)}",
            HelpName = "key=value",
            AllowMultipleArgumentsPerToken = false,
        });
        update.Add(new Option<string[]>("--unset") { Description = "A tenant setting back to its default", HelpName = "key" });
        update.Add(SkipTest("Change connection data without a connection test"));

        var list = Define("list", "List tenants", Call(ListAsync), identifier: false);
        var status = new Option<string>("--status") { Description = "Show only these tenants (default: all that are not deleted)" };
        status.AcceptOnlyFromAmong("Enabled", "Disabled", "Deleted", "all");
        list.Add(status);

        var enable = Define("enable", "Test the connection and enable a tenant", Call(EnableAsync));
        enable.Add(SkipTest("Enable without a connection test"));

        var disable = Define("disable", "Refuse new requests of a tenant", Call(DisableAsync));
        disable.Add(new Option<string>("--reason") { Description = "Why, at most 200 characters" });

        var delete = Define("delete", "Delete a tenant for good; its identifier stays reserved", Call(DeleteAsync));
        delete.Add(new Option<string>("--confirm") { Description = "The identifier again", HelpName = "identifier" });

        var rotate = Define("rotate-secret", "Create a new secret and print it once", Call(RotateAsync));
        rotate.Add(new Option<int?>("--grace-days") { Description = "Days the old secret stays valid, 0-30 (default 7)" });

        var test = Define("test", "Test the connection to the database of a tenant", Call(TestAsync));
        test.Add(new Option<int?>("--timeout") { Description = "Seconds for the whole test, 5-60 (default 15)" });

        var output = new Option<string>("--output") { Description = "table or json", Recursive = true, DefaultValueFactory = _ => "table" };
        output.AcceptOnlyFromAmong("table", "json");
        return new Command("tenant", "Tenant registry commands")
        {
            add,
            list,
            Define("show", "Show a tenant without its password and secrets", Call(ShowAsync)),
            update,
            enable,
            disable,
            delete,
            rotate,
            Define("revoke-secret", "Make the previous secret invalid at once", Call(RevokeAsync)),
            test,
            output,
            new Option<string>("--actor") { Description = $"Who makes the change, for the audit trail (or environment variable {ActorEnv})", Recursive = true },
        };
    }

    private static Command Define(string name, string description, Func<ParseResult, CancellationToken, Task<int>> action, bool identifier = true)
    {
        var command = new Command(name, description);
        if (identifier)
        {
            command.Add(new Argument<string>("identifier") { Description = "Public identifier of the tenant (tn_...)" });
        }

        command.SetAction(action);
        return command;
    }

    private static Option<bool> SkipTest(string description) => new("--skip-test") { Description = description };

    private static void AddConnectionOptions(Command command)
    {
        command.Add(new Option<string>("--name") { Description = "Display name, 1-100 characters" });
        command.Add(new Option<string>("--host") { Description = "DNS name or IP address of the SQL Server" });
        command.Add(new Option<int?>("--port") { Description = "TCP port (default 1433)" });
        command.Add(new Option<string>("--database") { Description = "Database name" });
        command.Add(new Option<string>("--username") { Description = "Read-only SQL login" });
        command.Add(new Option<bool>("--password-stdin") { Description = "Read the password of the login from standard input" });
        var encrypt = new Option<string>("--encrypt") { Description = "Strict (SQL Server 2022 or later) or Mandatory" };
        encrypt.AcceptOnlyFromAmong("Strict", "Mandatory");
        command.Add(encrypt);
        command.Add(new Option<string>("--host-name-in-certificate") { Description = "Name in the server certificate, when it is not the host" });
        command.Add(new Option<bool?>("--trust-server-certificate")
        {
            Description = "true: encrypt, but do not check the server certificate (needs --encrypt Mandatory; only for a server that has no certificate a client can check)",
        });
    }

    private static async Task<int> AddAsync(ITenantAdmin admin, Arguments args, PasswordInput password, CancellationToken ct)
    {
        var actor = args.Actor; // checked before anybody types a password
        var encrypt = args.Encrypt ?? throw Invalid("encrypt", "must be Strict or Mandatory");
        var created = await admin.AddAsync(
            new AddTenant
            {
                Name = args.Text("--name") ?? "",
                Host = args.Text("--host") ?? "",
                Port = args.Number("--port") ?? 1433,
                Database = args.Text("--database") ?? "",
                Username = args.Text("--username") ?? "",
                Password = args.Flag("--password-stdin") ? await password.ReadAsync(ct)
                    : password.CanPrompt ? PasswordInput.Prompt(args.Stderr)
                    : throw Invalid("password", "use --password-stdin; there is no terminal to ask for it"),
                Encrypt = encrypt,
                HostNameInCertificate = args.Text("--host-name-in-certificate"),
                TrustServerCertificate = args.Switch("--trust-server-certificate") ?? false,
                SkipTest = args.Flag("--skip-test"),
            },
            actor,
            ct);
        var secret = created.Secret.Reveal();
        await args.Output.WriteAsync(
            new { created.Identifier, Secret = secret, created.Status, created.Test },
            [("Identifier", created.Identifier), ("Secret", secret), ("Note", StoreSecret), ("Status", created.Status), ("Test", created.Test?.Overall.ToString() ?? "skipped")],
            created.Test);
        return ExitCodes.Ok;
    }

    private static async Task<int> UpdateAsync(ITenantAdmin admin, Arguments args, PasswordInput password, CancellationToken ct)
    {
        var updated = await admin.UpdateAsync(
            args.Identifier,
            new UpdateTenant
            {
                Name = args.Text("--name"),
                Host = args.Text("--host"),
                Port = args.Number("--port"),
                Database = args.Text("--database"),
                Username = args.Text("--username"),
                Password = args.Flag("--password-stdin") ? await password.ReadAsync(ct) : null,
                Encrypt = args.Encrypt,
                HostNameInCertificate = args.Text("--host-name-in-certificate"),
                TrustServerCertificate = args.Switch("--trust-server-certificate"),
                MonthlyBudgetUsd = args.Amount("--budget"),
                EvalSnapshotId = args.Text("--eval-snapshot"),
                DeliveryChannels = args.Text("--channels") is { } channels ? channels.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : null,
                WhatsAppMode = args.Text("--whatsapp-mode"),
                WhatsAppAllowPii = args.Switch("--whatsapp-allow-pii"),
                Settings = args.Settings("--setting"),
                Unset = args.Texts("--unset"),
                SkipTest = args.Flag("--skip-test"),
            },
            expectedRowVersion: null,
            args.Actor,
            ct);
        await args.Output.WriteAsync(
            new { updated.Tenant.Identifier, updated.ChangedFields, updated.Test },
            [
                ("Identifier", updated.Tenant.Identifier),
                ("Changed", updated.ChangedFields.Count == 0 ? "nothing" : string.Join(", ", updated.ChangedFields)),
                ("Test", updated.Test?.Overall.ToString() ?? "not run"),
            ],
            updated.Test);
        return ExitCodes.Ok;
    }

    private static async Task<int> ListAsync(ITenantAdmin admin, Arguments args, CancellationToken ct)
    {
        var filter = args.Text("--status") is { } status ? Enum.Parse<TenantStatusFilter>(status, ignoreCase: true) : TenantStatusFilter.NotDeleted;
        await args.Output.WriteListAsync(await admin.ListAsync(filter, ct));
        return ExitCodes.Ok;
    }

    private static async Task<int> ShowAsync(ITenantAdmin admin, Arguments args, CancellationToken ct)
    {
        var tenant = await admin.GetAsync(args.Identifier, ct);
        await args.Output.WriteAsync(
            tenant,
            [
                ("Identifier", tenant.Identifier), ("Tenant id", tenant.TenantId), ("Name", tenant.Name), ("Status", tenant.Status),
                ("Reason", tenant.StatusReason), ("Host", tenant.Host), ("Port", tenant.Port), ("Database", tenant.Database),
                ("Username", tenant.Username), ("Encrypt", tenant.Encrypt), ("Host name in certificate", tenant.HostNameInCertificate),
                ("Trust server certificate", tenant.TrustServerCertificate ? "yes: the certificate is not checked" : "no"),
                ("Settings", TenantSettingRules.Effective(tenant.Settings).ToJsonString()), ("Secret set", tenant.SecretSetAt),
                ("Previous secret valid until", tenant.PreviousValidUntil), ("Created", tenant.CreatedAt), ("Created by", tenant.CreatedBy),
                ("Updated", tenant.UpdatedAt), ("Updated by", tenant.UpdatedBy), ("Deleted", tenant.DeletedAt), ("Version", tenant.RowVersion),
                ("Last test", tenant.LastTest?.AtUtc), ("Last test by", tenant.LastTest?.RunBy), ("Last test result", tenant.LastTest?.Overall),
            ],
            tenant.LastTest);
        return ExitCodes.Ok;
    }

    private static async Task<int> EnableAsync(ITenantAdmin admin, Arguments args, CancellationToken ct)
    {
        var skipTest = args.Flag("--skip-test");
        var tenant = await admin.SetStatusAsync(args.Identifier, TenantStatus.Enabled, null, skipTest, args.Actor, ct);
        var test = skipTest ? null : tenant.LastTest;
        await args.Output.WriteAsync(
            new { tenant.Identifier, tenant.Status, Test = test },
            [("Identifier", tenant.Identifier), ("Status", tenant.Status), ("Test", test?.Overall.ToString() ?? "skipped")],
            test);
        return ExitCodes.Ok;
    }

    private static async Task<int> DisableAsync(ITenantAdmin admin, Arguments args, CancellationToken ct)
    {
        var tenant = await admin.SetStatusAsync(args.Identifier, TenantStatus.Disabled, args.Text("--reason"), false, args.Actor, ct);
        await args.Output.WriteAsync(
            new { tenant.Identifier, tenant.Status, tenant.StatusReason },
            [("Identifier", tenant.Identifier), ("Status", tenant.Status), ("Reason", tenant.StatusReason)]);
        return ExitCodes.Ok;
    }

    private static async Task<int> DeleteAsync(ITenantAdmin admin, Arguments args, CancellationToken ct)
    {
        await admin.DeleteAsync(args.Identifier, args.Text("--confirm"), args.Actor, ct);
        await args.WriteMessageAsync("deleted (identifier reserved)");
        return ExitCodes.Ok;
    }

    private static async Task<int> RotateAsync(ITenantAdmin admin, Arguments args, CancellationToken ct)
    {
        var rotated = await admin.RotateSecretAsync(args.Identifier, args.Number("--grace-days"), args.Actor, ct);
        var secret = rotated.Secret.Reveal();
        await args.Output.WriteAsync(
            new { args.Identifier, Secret = secret, rotated.PreviousValidUntil },
            [
                ("Identifier", args.Identifier), ("Secret", secret), ("Note", StoreSecret),
                ("Previous secret valid until", (object?)rotated.PreviousValidUntil ?? "no longer valid"),
            ]);
        return ExitCodes.Ok;
    }

    private static async Task<int> RevokeAsync(ITenantAdmin admin, Arguments args, CancellationToken ct)
    {
        var revoked = await admin.RevokePreviousSecretAsync(args.Identifier, args.Actor, ct);
        await args.WriteMessageAsync(revoked ? "previous secret revoked" : "nothing to revoke");
        return ExitCodes.Ok;
    }

    private static async Task<int> TestAsync(ITenantAdmin admin, Arguments args, CancellationToken ct)
    {
        TimeSpan? budget = args.Number("--timeout") is { } seconds ? TimeSpan.FromSeconds(seconds) : null;
        var report = await admin.TestAsync(args.Identifier, budget, args.Actor, ct);
        await args.Output.WriteTestAsync(report);
        return report.Overall == ConnectionCheckStatus.Fail ? ExitCodes.TestFailed : ExitCodes.Ok;
    }

    private static Func<ParseResult, CancellationToken, Task<int>> Call(Func<ITenantAdmin, Arguments, CancellationToken, Task<int>> action) =>
        async (result, ct) =>
        {
            var args = new Arguments(result);
            try
            {
                await using var services = CreateServices();
                try
                {
                    services.GetRequiredService<IStartupValidator>().Validate();
                }
                catch (InvalidOperationException) // its message quotes the value
                {
                    await args.Stderr.WriteLineAsync("CONFIG_MISSING: a Colorfly setting has a value of the wrong type.");
                    return ExitCodes.ConfigMissing;
                }

                return await action(services.GetRequiredService<ITenantAdmin>(), args, ct);
            }
            catch (TenantAdminException ex)
            {
                return await WriteErrorAsync(ex, args);
            }
            catch (OptionsValidationException ex)
            {
                await args.Stderr.WriteLineAsync($"CONFIG_MISSING: {string.Join(' ', ex.Failures)}"); // names settings, not values
                return ExitCodes.ConfigMissing;
            }
        };

    private static ServiceProvider CreateServices()
    {
        var configuration = new ConfigurationManager();
        configuration.AddEnvironmentVariables();
        configuration.AddSecretFiles();

        // No log provider: what the operator must know is in the result or the error.
        return new ServiceCollection()
            .AddLogging()
            .AddTenantRegistry(configuration, RegistryMigrator.Migrate, _ => $"cli:{Environment.MachineName}")
            .BuildServiceProvider();
    }

    private static TenantAdminException Invalid(string field, string message) =>
        new(TenantAdminError.ValidationFailed, "Nothing was changed.") { Fields = [new(field, message)] };

    private static async Task<int> WriteErrorAsync(TenantAdminException error, Arguments args)
    {
        if (error.Fields.Count == 0)
        {
            await args.Stderr.WriteLineAsync($"{error.Code}: {error.Message}");
        }

        foreach (var field in error.Fields)
        {
            await args.Stderr.WriteLineAsync($"{error.Code}: {field.Field}: {field.Message}");
        }

        if (error.Test is { } test)
        {
            await args.ErrorOutput.WriteTestAsync(test);
        }

        return error.Error switch
        {
            TenantAdminError.ValidationFailed => ExitCodes.ValidationFailed,
            TenantAdminError.NotFound => ExitCodes.NotFound,
            TenantAdminError.Conflict or TenantAdminError.PreconditionFailed => ExitCodes.Conflict,
            TenantAdminError.TestFailed => ExitCodes.TestFailed,
            TenantAdminError.AuditUnavailable => ExitCodes.AuditUnavailable,
            _ => ExitCodes.RegistryUnavailable,
        };
    }

    /// <summary>The parsed command line.</summary>
    private sealed class Arguments(ParseResult result)
    {
        private readonly bool json = result.GetValue<string>("--output") == "json";

        public TextWriter Stderr => result.InvocationConfiguration.Error;

        public TenantOutput Output => new(result.InvocationConfiguration.Output, json);

        public TenantOutput ErrorOutput => new(Stderr, json);

        public string Identifier => result.GetValue<string>("identifier") ?? "";

        public SqlEncryptMode? Encrypt => Text("--encrypt") is { } mode ? Enum.Parse<SqlEncryptMode>(mode) : null;

        /// <summary>Required for every change; the OS user is recorded next to the self-declared name (DR-0098).</summary>
        public Actor Actor
        {
            get
            {
                var name = Text("--actor") ?? Environment.GetEnvironmentVariable(ActorEnv);
                return string.IsNullOrWhiteSpace(name)
                    ? throw Invalid("--actor", string.Create(CultureInfo.InvariantCulture, $"is required (or environment variable {ActorEnv})"))
                    : new(name, ActorType.Cli, Environment.UserName);
            }
        }

        public string? Text(string option) => result.GetValue<string>(option);

        public string[] Texts(string option) => result.GetValue<string[]>(option) ?? [];

        /// <summary>Each <c>key=value</c>; the value may contain <c>=</c>, a missing one is empty and then refused by the rules.</summary>
        public IReadOnlyList<KeyValuePair<string, string>> Settings(string option) => [.. Texts(option).Select(item =>
            item.IndexOf('=', StringComparison.Ordinal) is var at and >= 0 ? new KeyValuePair<string, string>(item[..at].Trim(), item[(at + 1)..]) : new(item.Trim(), ""))];

        public int? Number(string option) => result.GetValue<int?>(option);

        public decimal? Amount(string option) => result.GetValue<decimal?>(option);

        public bool? Switch(string option) => result.GetValue<bool?>(option);

        public bool Flag(string option) => result.GetValue<bool>(option);

        public Task WriteMessageAsync(string message) => Output.WriteAsync(new { Identifier, Result = message }, [("Result", message)]);
    }
}
