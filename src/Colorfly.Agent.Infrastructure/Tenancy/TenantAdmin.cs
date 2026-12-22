using System.Text.Json.Nodes;
using Colorfly.Agent.Core.Audit;
using Colorfly.Agent.Core.Tenancy;
using Microsoft.Extensions.Options;

namespace Colorfly.Agent.Infrastructure.Tenancy;

/// <summary>
/// The use cases UC-TEN-01 to -04. A connection test runs before the write transaction, so that a slow tenant never locks
/// the registry; the change is then refused when somebody else changed the tenant meanwhile.
/// </summary>
/// <param name="store">The registry file.</param>
/// <param name="keyRing">Checked before a test, so that missing keys are not reported as a wrong password.</param>
/// <param name="protector">Encrypts new passwords.</param>
/// <param name="hasher">Hashes new secrets.</param>
/// <param name="tester">Runs the connection test.</param>
/// <param name="audit">For events without a change of the registry.</param>
/// <param name="tenancy">Default grace period.</param>
/// <param name="tenantDb">Default test budget.</param>
/// <param name="time">Clock.</param>
/// <param name="connections">Breaker states; null in a process without tenant connections.</param>
internal sealed partial class TenantAdmin(
    RegistryStore store,
    KeyRing keyRing,
    CredentialProtector protector,
    SecretHasher hasher,
    TenantConnectionTester tester,
    IAuditLog audit,
    IOptions<TenancyOptions> tenancy,
    IOptions<TenantDbOptions> tenantDb,
    TimeProvider time,
    ITenantDb? connections = null) : ITenantAdmin, IRolePolicyAdmin
{
    private const string Untested = "untested";

    public Task<TenantCreated> AddAsync(AddTenant cmd, Actor actor, CancellationToken ct) => TranslateAsync(async () =>
    {
        ArgumentNullException.ThrowIfNull(cmd);
        var rules = new TenantRules();
        rules.Actor(actor);
        var password = rules.Password(cmd.Password);
        var (name, host, port) = (rules.Name(cmd.Name), rules.Host(cmd.Host), rules.Port(cmd.Port));
        var (database, username) = (rules.Database(cmd.Database), rules.Username(cmd.Username));
        var (encrypt, certificateName) = (rules.Encrypt(cmd.Encrypt), rules.HostNameInCertificate(cmd.HostNameInCertificate));
        rules.TrustServerCertificate(cmd.TrustServerCertificate, encrypt);
        rules.ThrowIfInvalid();

        var tenantId = Guid.NewGuid();
        RefuseDuplicate(store.ReadAll().Tenants, tenantId, name, host, port, database);
        var secret = TenantSecret.New();
        var secretHash = hasher.Hash(secret);
        var now = Now();
        var row = new TenantRow
        {
            TenantId = tenantId,
            Identifier = TenantIdentifier.New(),
            DisplayName = name,
            Status = cmd.SkipTest ? TenantStatus.Disabled : TenantStatus.Enabled,
            StatusReason = cmd.SkipTest ? Untested : null,
            Host = host,
            Port = port,
            Database = database,
            Username = username,
            EncryptedPassword = protector.Protect(tenantId, password),
            Encrypt = encrypt,
            HostNameInCertificate = certificateName,
            TrustServerCertificate = cmd.TrustServerCertificate,
            SecretHashCurrent = secretHash,
            SecretSetAt = now,
            CreatedAt = now,
            UpdatedAt = now,
            CreatedBy = actor.Name,
            UpdatedBy = actor.Name,
        };

        if (!cmd.SkipTest)
        {
            row.LastTest = await RunTestAsync(row, TestBudget(null), actor, ct);

            // The identifier of a tenant that will never exist would only mislead.
            await RequirePassedAsync(row.LastTest, new AuditEvent("tenant.add", actor.Name, AuditOutcome.Failed)
            {
                Payload = Payload(actor, null, [("name", name), .. Failure(row.LastTest)]),
            });
        }

        using var change = store.BeginChange();
        RefuseDuplicate(change.ReadAll(), tenantId, name, host, port, database);
        change.Insert(row);
        await change.CommitAsync(
            Event(
                "tenant.created", row, actor, ("status", row.Status), ("testOverall", row.LastTest?.Overall), ("skipTest", cmd.SkipTest)),
            now,
            ct);
        return new TenantCreated(row.Identifier, secret, row.Status, row.LastTest);
    });

    public Task<TenantUpdated> UpdateAsync(
        string identifier, UpdateTenant cmd, long? expectedRowVersion, Actor actor, CancellationToken ct) => TranslateAsync(async () =>
    {
        ArgumentNullException.ThrowIfNull(cmd);
        var rules = new TenantRules();
        rules.Actor(actor);
        var name = cmd.Name is null ? null : rules.Name(cmd.Name);
        var host = cmd.Host is null ? null : rules.Host(cmd.Host);
        int? port = cmd.Port is { } p ? rules.Port(p) : null;
        var database = cmd.Database is null ? null : rules.Database(cmd.Database);
        var username = cmd.Username is null ? null : rules.Username(cmd.Username);
        var password = cmd.Password is null ? null : rules.Password(cmd.Password);
        SqlEncryptMode? encrypt = cmd.Encrypt is { } e ? rules.Encrypt(e) : null;
        var certificateName = cmd.HostNameInCertificate is null ? null : rules.HostNameInCertificate(cmd.HostNameInCertificate);
        decimal? budget = cmd.MonthlyBudgetUsd is { } usd ? rules.MonthlyBudget(usd) : null;
        var snapshot = cmd.EvalSnapshotId is null ? null : rules.EvalSnapshot(cmd.EvalSnapshotId);
        rules.ThrowIfInvalid();
        var settingErrors = TenantSettingRules.Check(cmd.Settings, cmd.Unset, out var settingChanges);
        if (settingErrors.Count > 0)
        {
            throw new TenantAdminException(TenantAdminError.ValidationFailed, "Nothing was changed.") { Fields = settingErrors };
        }

        var row = FindToChange(identifier);
        if (expectedRowVersion is { } expected && expected != row.RowVersion)
        {
            throw new TenantAdminException(TenantAdminError.PreconditionFailed, "The tenant was changed since it was read.");
        }

        var pair = new TenantRules(); // the two fields together, as they will be stored
        pair.TrustServerCertificate(cmd.TrustServerCertificate ?? row.TrustServerCertificate, encrypt ?? row.Encrypt);
        pair.ThrowIfInvalid();

        var before = row.RowVersion;
        var changed = new List<string>();
        Apply("host", host, row.Host, v => row.Host = v);
        Apply("port", port, row.Port, v => row.Port = v!.Value);
        Apply("database", database, row.Database, v => row.Database = v);
        Apply("username", username, row.Username, v => row.Username = v);
        Apply("encrypt", encrypt, row.Encrypt, v => row.Encrypt = v!.Value);
        if (cmd.HostNameInCertificate is not null && certificateName != row.HostNameInCertificate)
        {
            changed.Add("hostNameInCertificate");
            row.HostNameInCertificate = certificateName;
        }

        Apply("trustServerCertificate", cmd.TrustServerCertificate, row.TrustServerCertificate, v => row.TrustServerCertificate = v!.Value);

        if (password is not null)
        {
            changed.Add("sqlPassword"); // never compared with the old one: the answer would confirm a guess
            row.EncryptedPassword = protector.Protect(row.TenantId, password);
        }

        var connectionChanged = changed.Count > 0;
        Apply("name", name, row.DisplayName, v => row.DisplayName = v);

        var oldBudget = row.Settings.Budget.MonthlyUsd;
        Apply("budget.monthlyUsd", budget, oldBudget, v => row.SetMonthlyBudget(v!.Value));
        if (cmd.EvalSnapshotId is not null && snapshot != row.Settings.EvalSnapshotId)
        {
            changed.Add("evalSnapshotId"); // not with Apply: null is a value here
            row.SetEvalSnapshot(snapshot);
        }

        if (cmd.DeliveryChannels is not null || cmd.WhatsAppMode is not null || cmd.WhatsAppAllowPii is not null)
        {
            var channels = cmd.DeliveryChannels?.Select(channel => channel.Trim().ToLowerInvariant()).Distinct(StringComparer.Ordinal).ToList();
            if (channels?.Any(channel => !Core.Delivery.Channels.IsKnown(channel)) == true || cmd.WhatsAppMode is not (null or "document" or "link"))
            {
                throw new TenantAdminException(TenantAdminError.ValidationFailed, "Nothing was changed.") { Fields = [new("delivery", "channels are email and whatsapp; the WhatsApp mode is document or link")] };
            }

            var old = row.Settings.Delivery;
            row.SetDelivery(channels, cmd.WhatsAppMode, cmd.WhatsAppAllowPii);
            var updated = row.Settings.Delivery;
            if (!old.Channels.SequenceEqual(updated.Channels) || old.WhatsAppMode != updated.WhatsAppMode || old.WhatsAppAllowPii != updated.WhatsAppAllowPii)
            {
                changed.Add("delivery");
            }
        }

        // E02 §6.2: key names with old and new values; the settings hold no secrets.
        var settingValues = new JsonObject();
        foreach (var setting in settingChanges)
        {
            var old = TenantSettingRules.ValueOf(row.Settings, setting.Key);
            row.Apply(setting);
            var updated = TenantSettingRules.ValueOf(row.Settings, setting.Key);
            if (!JsonNode.DeepEquals(old, updated))
            {
                changed.Add(setting.Key);
                settingValues[setting.Key] = new JsonObject { ["old"] = old, ["new"] = updated };
            }
        }

        (string, object?)[] fields = [("changedFields", changed), ("skipTest", cmd.SkipTest)];
        if (settingValues.Count > 0)
        {
            fields = [.. fields, ("settings", settingValues)];
        }

        if (changed.Contains("budget.monthlyUsd"))
        {
            fields = [.. fields, ("oldMonthlyUsd", oldBudget), ("newMonthlyUsd", budget)];
        }

        if (changed.Contains("evalSnapshotId"))
        {
            fields = [.. fields, ("newEvalSnapshotId", snapshot)];
        }

        if (changed.Count == 0)
        {
            await audit.WriteEventAsync(Event("tenant.updated", row, actor, fields) with { Outcome = AuditOutcome.NoOp }, ct);
            return new TenantUpdated(ToDetail(row), changed, null);
        }

        RefuseDuplicate(store.ReadAll().Tenants, row.TenantId, row.DisplayName, row.Host, row.Port, row.Database);
        if (connectionChanged)
        {
            row.LastTest = null; // it belongs to the old connection data
            if (!cmd.SkipTest)
            {
                row.LastTest = await RunTestAsync(row, TestBudget(null), actor, ct);
                await RequirePassedAsync(row.LastTest, Event("tenant.updated", row, actor, [.. fields, .. Failure(row.LastTest)]));
            }
        }

        using var change = store.BeginChange();
        var all = change.ReadAll();
        RequireUnchanged(all, row.TenantId, before);
        RefuseDuplicate(all, row.TenantId, row.DisplayName, row.Host, row.Port, row.Database);
        var test = connectionChanged ? row.LastTest : null;
        await SaveAsync(change, row, actor, Event("tenant.updated", row, actor, [.. fields, ("testOverall", test?.Overall)]), ct);
        return new TenantUpdated(ToDetail(row), changed, test);

        void Apply<T>(string field, T? value, object current, Action<T> set)
        {
            if (value is not null && !value.Equals(current))
            {
                changed.Add(field);
                set(value);
            }
        }
    });

    public Task<TenantDetail> SetStatusAsync(
        string identifier, TenantStatus target, string? reason, bool skipTest, Actor actor, CancellationToken ct) => TranslateAsync(async () =>
    {
        if (target is not (TenantStatus.Enabled or TenantStatus.Disabled))
        {
            throw new ArgumentOutOfRangeException(nameof(target));
        }

        var rules = new TenantRules();
        rules.Actor(actor);
        reason = rules.Reason(reason);
        rules.ThrowIfInvalid();

        var row = FindToChange(identifier);
        if (row.Status == target)
        {
            throw new TenantAdminException(TenantAdminError.Conflict, $"The tenant is already {target}.");
        }

        var before = row.RowVersion;
        var enable = target == TenantStatus.Enabled;
        var type = enable ? "tenant.enabled" : "tenant.disabled";
        (string, object?)[] fields = [("reason", reason)];
        if (enable)
        {
            fields = [.. fields, ("skipTest", skipTest)];
            if (!skipTest)
            {
                row.LastTest = await RunTestAsync(row, TestBudget(null), actor, ct);
                await RequirePassedAsync(row.LastTest, Event(type, row, actor, [.. fields, .. Failure(row.LastTest)]));
                fields = [.. fields, ("testOverall", row.LastTest.Overall)];
            }
        }

        using var change = store.BeginChange();
        RequireUnchanged(change.ReadAll(), row.TenantId, before);
        row.Status = target;
        row.StatusReason = enable ? null : reason;
        await SaveAsync(change, row, actor, Event(type, row, actor, fields), ct);
        return ToDetail(row);
    });

    public Task DeleteAsync(string identifier, string? confirm, Actor actor, CancellationToken ct) => TranslateAsync(async () =>
    {
        var rules = new TenantRules();
        rules.Actor(actor);
        rules.Confirmation(confirm, identifier);
        rules.ThrowIfInvalid();

        using var change = store.BeginChange();
        var row = ToChange(change.ReadAll().FirstOrDefault(r => r.Identifier == identifier));
        row.Status = TenantStatus.Deleted;
        row.StatusReason = null;
        row.DeletedAt = Now();
        row.EncryptedPassword = null;
        row.SecretHashCurrent = null;
        row.SecretHashPrevious = null;
        row.PreviousValidUntil = null;
        await SaveAsync(change, row, actor, Event("tenant.deleted", row, actor), ct);
        return true;
    });

    public Task<SecretRotated> RotateSecretAsync(string identifier, int? graceDays, Actor actor, CancellationToken ct) => TranslateAsync(async () =>
    {
        var rules = new TenantRules();
        rules.Actor(actor);
        var grace = rules.GraceDays(graceDays ?? tenancy.Value.DefaultGraceDays);
        rules.ThrowIfInvalid();

        var secret = TenantSecret.New();
        var secretHash = hasher.Hash(secret);
        using var change = store.BeginChange();
        var row = ToChange(change.ReadAll().FirstOrDefault(r => r.Identifier == identifier));
        var now = Now();
        row.PreviousValidUntil = grace == 0 ? null : now.AddDays(grace);
        row.SecretHashPrevious = grace == 0 ? null : row.SecretHashCurrent;
        row.SecretHashCurrent = secretHash;
        row.SecretSetAt = now;
        await SaveAsync(change, row, actor, Event("tenant.secret_rotated", row, actor, ("graceUntil", row.PreviousValidUntil)), ct);
        return new SecretRotated(secret, row.PreviousValidUntil);
    });

    public Task<bool> RevokePreviousSecretAsync(string identifier, Actor actor, CancellationToken ct) => TranslateAsync(async () =>
    {
        var rules = new TenantRules();
        rules.Actor(actor);
        rules.ThrowIfInvalid();

        using var change = store.BeginChange();
        var row = ToChange(change.ReadAll().FirstOrDefault(r => r.Identifier == identifier));
        var revoked = Event("tenant.secret_revoked", row, actor);
        if (row.SecretHashPrevious is null || row.PreviousValidUntil <= Now())
        {
            await audit.WriteEventAsync(revoked with { Outcome = AuditOutcome.NoOp }, ct);
            return false;
        }

        row.SecretHashPrevious = null;
        row.PreviousValidUntil = null;
        await SaveAsync(change, row, actor, revoked, ct);
        return true;
    });

    public Task<IReadOnlyList<string>> ChangeAdminAllowListAsync(string identifier, string userCode, bool add, Actor actor, CancellationToken ct) => TranslateAsync<IReadOnlyList<string>>(async () =>
    {
        var rules = new TenantRules();
        rules.Actor(actor);
        rules.ThrowIfInvalid();
        if (userCode is null || !UserCodes.IsValid(userCode))
        {
            // The value is not repeated: it was typed by the operator and can be anything.
            throw new TenantAdminException(TenantAdminError.ValidationFailed, "Nothing was changed.")
            {
                Fields = [new("userCode", "must have 1 to 64 characters A-Z, a-z, 0-9 or . _ : / -")],
            };
        }

        using var change = store.BeginChange();
        var row = ToChange(change.ReadAll().FirstOrDefault(r => r.Identifier == identifier));
        var codes = row.Settings.AdminAllowList.ToList();
        var listed = codes.Contains(userCode, StringComparer.Ordinal);
        var changed = Event("role_policy.admin_allow_list_changed", row, actor, ("userCode", userCode), ("change", add ? "added" : "removed"));
        if (add && listed)
        {
            await audit.WriteEventAsync(changed with { Outcome = AuditOutcome.NoOp }, ct);
            return codes;
        }

        if (!add && !listed)
        {
            throw new TenantAdminException(TenantAdminError.NotFound, "The code is not on the ADMIN allow-list of the tenant.");
        }

        if (add)
        {
            codes.Add(userCode);
        }
        else
        {
            codes.Remove(userCode);
        }

        row.SetAdminAllowList(codes);
        await SaveAsync(change, row, actor, changed, ct);
        return codes;
    });

    public Task<ConnectionTestReport> TestAsync(string identifier, TimeSpan? budget, Actor actor, CancellationToken ct) => TranslateAsync(async () =>
    {
        var rules = new TenantRules();
        rules.Actor(actor);
        var limit = rules.TestBudget(TestBudget(budget));
        rules.ThrowIfInvalid();

        var row = FindToChange(identifier);
        row.LastTest = await RunTestAsync(row, limit, actor, ct);

        using var change = store.BeginChange();
        RequireUnchanged(change.ReadAll(), row.TenantId, row.RowVersion);
        change.Update(row); // the tenant itself did not change, so it keeps its version
        await change.CommitAsync(
            Event(
                "tenant.tested",
                row,
                actor,
                ("overall", row.LastTest.Overall),
                ("failedChecks", FailedChecks(row.LastTest)),
                ("durationMs", row.LastTest.DurationMs)),
            Now(),
            ct);
        return row.LastTest;
    });

    public Task<IReadOnlyList<TenantSummary>> ListAsync(TenantStatusFilter filter, CancellationToken ct) => TranslateAsync(() =>
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult<IReadOnlyList<TenantSummary>>(store.ReadAll().Tenants
            .Where(r => filter switch
            {
                TenantStatusFilter.NotDeleted => r.Status != TenantStatus.Deleted,
                TenantStatusFilter.Enabled => r.Status == TenantStatus.Enabled,
                TenantStatusFilter.Disabled => r.Status == TenantStatus.Disabled,
                TenantStatusFilter.Deleted => r.Status == TenantStatus.Deleted,
                TenantStatusFilter.All => true,
                _ => throw new ArgumentOutOfRangeException(nameof(filter)),
            })
            .Select(r => new TenantSummary(
                r.Identifier, r.DisplayName, r.Status, r.Host, r.Database, r.LastTest?.AtUtc, r.LastTest?.Overall, r.CreatedAt))
            .ToList());
    });

    public Task<TenantDetail> GetAsync(string identifier, CancellationToken ct) => TranslateAsync(() =>
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(ToDetail(store.Find(identifier) ?? throw NotFound()));
    });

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
        catch (RegistryException ex)
        {
            throw new TenantAdminException(
                ex.Problem == RegistryProblem.Duplicate ? TenantAdminError.Conflict : TenantAdminError.RegistryUnavailable, ex.Message);
        }
    }

    private static TenantAdminException NotFound() => new(TenantAdminError.NotFound, "There is no tenant with this identifier.");

    private static TenantRow ToChange(TenantRow? row) => row switch
    {
        null => throw NotFound(),
        { Status: TenantStatus.Deleted } => throw new TenantAdminException(TenantAdminError.Conflict, "The tenant is deleted."),
        _ => row,
    };

    /// <summary>Refuses a change that is based on an old state, for example because the connection test took some time.</summary>
    private static void RequireUnchanged(IEnumerable<TenantRow> all, Guid tenantId, long rowVersion)
    {
        if (all.FirstOrDefault(r => r.TenantId == tenantId)?.RowVersion != rowVersion)
        {
            throw new TenantAdminException(TenantAdminError.Conflict, "The tenant was changed by somebody else meanwhile. Try again.");
        }
    }

    private static void RefuseDuplicate(IEnumerable<TenantRow> all, Guid tenantId, string name, string host, int port, string database)
    {
        foreach (var other in all.Where(r => r.TenantId != tenantId && r.Status != TenantStatus.Deleted))
        {
            if (Same(other.Host, host) && other.Port == port && Same(other.Database, database))
            {
                throw new TenantAdminException(TenantAdminError.Conflict, $"The database is already registered as {other.Identifier}.");
            }

            if (Same(other.DisplayName, name))
            {
                throw new TenantAdminException(TenantAdminError.Conflict, $"The name is already used by {other.Identifier}.");
            }
        }

        static bool Same(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase);
    }

    private static List<string> FailedChecks(ConnectionTestReport test) =>
        test.Checks.Where(c => c.Status == ConnectionCheckStatus.Fail).Select(c => c.Name).ToList();

    private static (string, object?)[] Failure(ConnectionTestReport test) =>
        [("testOverall", test.Overall), ("failedChecks", FailedChecks(test))];

    private static AuditEvent Event(string type, TenantRow row, Actor actor, params (string Name, object? Value)[] fields) =>
        new(type, actor.Name, AuditOutcome.Succeeded) { TenantId = row.TenantId, Payload = Payload(actor, row.Identifier, fields) };

    private static Dictionary<string, object?> Payload(Actor actor, string? identifier, params (string Name, object? Value)[] fields)
    {
        var payload = new Dictionary<string, object?>
        {
            ["actorType"] = actor.Type switch
            {
                ActorType.Cli => "cli",
                ActorType.AdminApi => "adminApi",
                _ => "system",
            },
        };
        if (actor.OsUser is not null)
        {
            payload["osUser"] = actor.OsUser;
        }

        if (identifier is not null)
        {
            payload["identifier"] = identifier;
        }

        foreach (var (name, value) in fields)
        {
            payload[name] = value;
        }

        return payload;
    }

    private TenantRow FindToChange(string identifier) => ToChange(store.Find(identifier));

    private TimeSpan TestBudget(TimeSpan? budget) => budget ?? TimeSpan.FromSeconds(tenantDb.Value.TestBudgetSeconds);

    private async Task<ConnectionTestReport> RunTestAsync(TenantRow row, TimeSpan budget, Actor actor, CancellationToken ct)
    {
        keyRing.EnsureUsable();
        var report = await tester.TestAsync(row.TenantId, row.Target!, budget, ct);
        return report with { AtUtc = Now(), RunBy = actor.Name };
    }

    /// <summary>Ends the change when the test failed. Nothing was written then, so the event must not hide the report.</summary>
    private async Task RequirePassedAsync(ConnectionTestReport test, AuditEvent failure)
    {
        if (test.Overall != ConnectionCheckStatus.Fail)
        {
            return;
        }

        var message = "The connection test failed. Nothing was changed.";
        try
        {
            await audit.WriteEventAsync(failure with { Outcome = AuditOutcome.Failed }, CancellationToken.None);
        }
        catch (AuditWriteException)
        {
            message += " The audit trail is not available either.";
        }

        throw new TenantAdminException(TenantAdminError.TestFailed, message) { Test = test };
    }

    private async Task SaveAsync(RegistryChange change, TenantRow row, Actor actor, AuditEvent auditEvent, CancellationToken ct)
    {
        var now = Now();
        row.RowVersion++;
        row.UpdatedAt = now;
        row.UpdatedBy = actor.Name;
        change.Update(row);
        await change.CommitAsync(auditEvent, now, ct);
    }

    private TenantDetail ToDetail(TenantRow row) => new()
    {
        TenantId = row.TenantId,
        Identifier = row.Identifier,
        Name = row.DisplayName,
        Status = row.Status,
        StatusReason = row.StatusReason,
        Host = row.Host,
        Port = row.Port,
        Database = row.Database,
        Username = row.Username,
        Encrypt = row.Encrypt,
        HostNameInCertificate = row.HostNameInCertificate,
        TrustServerCertificate = row.TrustServerCertificate,
        Settings = row.Settings,
        SecretSetAt = row.SecretSetAt,
        PreviousValidUntil = row.PreviousValidUntil > Now() ? row.PreviousValidUntil : null,
        LastTest = row.LastTest,
        Breaker = connections?.GetBreakerState(row.TenantId),
        CreatedAt = row.CreatedAt,
        CreatedBy = row.CreatedBy,
        UpdatedAt = row.UpdatedAt,
        UpdatedBy = row.UpdatedBy,
        DeletedAt = row.DeletedAt,
        RowVersion = row.RowVersion,
    };

    /// <summary>The time in whole milliseconds, as the registry stores it.</summary>
    private DateTimeOffset Now()
    {
        var now = time.GetUtcNow();
        return now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMillisecond));
    }
}
