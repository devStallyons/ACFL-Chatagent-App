using System.Globalization;
using Colorfly.Agent.Core.Audit;
using Colorfly.Agent.Core.Privacy;
using Colorfly.Agent.Core.Runs;
using Colorfly.Agent.Core.Tenancy;

namespace Colorfly.Agent.Infrastructure.Privacy;

/// <inheritdoc cref="IUserEraser"/>
internal sealed class UserEraser(ErasureStore store, UserPseudonyms pseudonyms, IAuditLog audit, TimeProvider time) : IUserEraser
{
    public async Task<ErasureReport> EraseAsync(TenantContext tenant, string userId, string ticket, Actor actor, bool dryRun, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(tenant);
        Check(userId, ticket, actor);
        var pseudonym = pseudonyms.Of(tenant.TenantId, userId); // before anything: without the key nothing is erased
        try
        {
            if (dryRun)
            {
                return new(pseudonym, true, await store.CountAsync(tenant.TenantId, userId, ct));
            }

            var counts = await store.EraseAsync(
                tenant.TenantId,
                userId,
                pseudonym,
                ticket.Trim(),
                actor.Name,
                time.GetUtcNow(),
                counts => audit.WriteEventAsync(
                    new("privacy.user_erased", actor.Name, AuditOutcome.Succeeded)
                    {
                        TenantId = tenant.TenantId,
                        Payload = new Dictionary<string, object?>
                        {
                            ["actorType"] = actor.Type switch { ActorType.Cli => "cli", ActorType.AdminApi => "adminApi", _ => "system" },
                            ["osUser"] = actor.OsUser,
                            ["identifier"] = tenant.Identifier,
                            ["user"] = pseudonym, // never the user code itself
                            ["ticket"] = ticket.Trim(),
                            ["counts"] = counts.ToDictionary(count => count.Key, count => count.Value),
                        },
                    },
                    CancellationToken.None), // not cancelled: the erasure would stay without its event
                ct);
            return counts is null
                ? throw new TenantAdminException(
                    TenantAdminError.Conflict,
                    "A run of the user is still going. It has been asked to stop; nothing was erased. Run the command again in a minute.")
                : new(pseudonym, false, counts);
        }
        catch (AuditWriteException ex)
        {
            throw new TenantAdminException(TenantAdminError.AuditUnavailable, $"{ex.Message} Nothing was erased.");
        }
        catch (RunStoreException ex)
        {
            throw new TenantAdminException(TenantAdminError.RegistryUnavailable, $"{ex.Message} Nothing was erased.");
        }
    }

    private static void Check(string userId, string ticket, Actor actor)
    {
        var fields = new List<FieldError>();
        if (string.IsNullOrWhiteSpace(userId) || userId.Length > IUserEraser.MaxUser)
        {
            fields.Add(new("user", string.Create(CultureInfo.InvariantCulture, $"must have 1 to {IUserEraser.MaxUser} characters")));
        }

        if (string.IsNullOrWhiteSpace(ticket) || ticket.Trim().Length > IUserEraser.MaxTicket)
        {
            fields.Add(new("ticket", string.Create(CultureInfo.InvariantCulture, $"must have 1 to {IUserEraser.MaxTicket} characters")));
        }

        if (fields.Count > 0)
        {
            throw new TenantAdminException(TenantAdminError.ValidationFailed, "Nothing was erased.") { Fields = fields };
        }

        var rules = new TenantRules();
        rules.Actor(actor);
        rules.ThrowIfInvalid();
    }
}
