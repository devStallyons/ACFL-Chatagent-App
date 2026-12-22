using System.Globalization;
using Colorfly.Agent.Core.Audit;
using Colorfly.Agent.Core.Runs;
using Colorfly.Agent.Core.Tenancy;
using Colorfly.Agent.Core.Users;

namespace Colorfly.Agent.Infrastructure.Users;

/// <inheritdoc cref="ITenantUserAdmin"/>
internal sealed class TenantUserAdmin(TenantUserStore store, IAuditLog audit, TimeProvider time) : ITenantUserAdmin
{
    private const int CountedDays = 30;

    public async Task<IReadOnlyList<TenantUser>> ListAsync(TenantContext tenant, TenantUserStatus? status, string? role, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(tenant);
        var users = await TranslateAsync(() => store.ReadAsync(tenant.TenantId, null, Since, ct));
        return [.. users.Where(user => (status is null || user.Status == status) && (role is null || user.LastRole == role))];
    }

    public async Task<TenantUser> BlockAsync(TenantContext tenant, string userId, string reason, Actor actor, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(tenant);
        CheckActor(actor);
        reason = reason?.Trim() ?? "";
        if (reason.Length is 0 or > ITenantUserAdmin.MaxReason)
        {
            throw Invalid("reason", string.Create(CultureInfo.InvariantCulture, $"must have 1 to {ITenantUserAdmin.MaxReason} characters"));
        }

        var before = await SetAsync(tenant, userId, (reason, actor.Name, time.GetUtcNow()), "user.blocked", actor, ct);
        return before is null ? throw NotFound() : await ReadAsync(tenant, userId, ct);
    }

    public async Task<TenantUser> UnblockAsync(TenantContext tenant, string userId, Actor actor, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(tenant);
        CheckActor(actor);
        return await SetAsync(tenant, userId, null, "user.unblocked", actor, ct) switch
        {
            null => throw NotFound(),
            TenantUserStatus.Active => throw new TenantAdminException(TenantAdminError.Conflict, "The user is not blocked."),
            _ => await ReadAsync(tenant, userId, ct),
        };
    }

    private DateTimeOffset Since => time.GetUtcNow().AddDays(-CountedDays);

    private async Task<TenantUser> ReadAsync(TenantContext tenant, string userId, CancellationToken ct) =>
        (await TranslateAsync(() => store.ReadAsync(tenant.TenantId, userId, Since, ct))).SingleOrDefault() ?? throw NotFound();

    private Task<TenantUserStatus?> SetAsync(
        TenantContext tenant, string userId, (string Reason, string By, DateTimeOffset At)? block, string eventType, Actor actor, CancellationToken ct) =>
        TranslateAsync(() => store.SetAsync(
            tenant.TenantId,
            userId,
            block,
            () => audit.WriteEventAsync(
                new(eventType, actor.Name, AuditOutcome.Succeeded)
                {
                    TenantId = tenant.TenantId,
                    Payload = new Dictionary<string, object?>
                    {
                        ["actorType"] = actor.Type switch { ActorType.Cli => "cli", ActorType.AdminApi => "adminApi", _ => "system" },
                        ["osUser"] = actor.OsUser,
                        ["identifier"] = tenant.Identifier,
                        ["userCode"] = userId,
                        ["reason"] = block?.Reason,
                    },
                },
                CancellationToken.None), // not cancelled: the event would stay in the audit trail without its change
            ct));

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

    private static TenantAdminException NotFound() => new(TenantAdminError.NotFound, "The tenant has no user with this code; a user is known after the first run.");

    private static TenantAdminException Invalid(string field, string message) =>
        new(TenantAdminError.ValidationFailed, "Nothing was changed.") { Fields = [new(field, message)] };
}
