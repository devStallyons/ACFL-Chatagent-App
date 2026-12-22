namespace Colorfly.Agent.Core.Tenancy;

/// <summary>
/// Changes and shows the registry; used by the CLI and, from MVP, by the admin API (E02 §5.4). Every change is committed
/// only together with its audit event (BR-TEN-E02-19). All methods throw <see cref="TenantAdminException"/>.
/// </summary>
public interface ITenantAdmin
{
    Task<TenantCreated> AddAsync(AddTenant cmd, Actor actor, CancellationToken ct);

    /// <param name="identifier">Public identifier of the tenant.</param>
    /// <param name="cmd">The fields to change.</param>
    /// <param name="expectedRowVersion">When set, the change is refused if the tenant has another row version.</param>
    /// <param name="actor">Who makes the change.</param>
    /// <param name="ct">Cancels the call; a change is made completely or not at all.</param>
    Task<TenantUpdated> UpdateAsync(string identifier, UpdateTenant cmd, long? expectedRowVersion, Actor actor, CancellationToken ct);

    /// <summary>Enables or disables; <see cref="DeleteAsync"/> deletes.</summary>
    Task<TenantDetail> SetStatusAsync(string identifier, TenantStatus target, string? reason, bool skipTest, Actor actor, CancellationToken ct);

    /// <param name="identifier">Public identifier of the tenant.</param>
    /// <param name="confirm">Must be the same identifier again.</param>
    /// <param name="actor">Who deletes.</param>
    /// <param name="ct">Cancels the call.</param>
    Task DeleteAsync(string identifier, string? confirm, Actor actor, CancellationToken ct);

    /// <param name="identifier">Public identifier of the tenant.</param>
    /// <param name="graceDays">How long the old secret stays valid, 0-30 days; null for the configured default.</param>
    /// <param name="actor">Who rotates.</param>
    /// <param name="ct">Cancels the call.</param>
    Task<SecretRotated> RotateSecretAsync(string identifier, int? graceDays, Actor actor, CancellationToken ct);

    /// <summary>False when there was no previous secret to revoke.</summary>
    Task<bool> RevokePreviousSecretAsync(string identifier, Actor actor, CancellationToken ct);

    /// <summary>
    /// Adds a user code to the ADMIN allow-list of the tenant, or removes it (E14 §3.11 step 5, DR-0234). Adding a code that
    /// is on the list changes nothing; removing one that is not is <see cref="TenantAdminError.NotFound"/>.
    /// </summary>
    /// <param name="identifier">Public identifier of the tenant.</param>
    /// <param name="userCode">In the format of the header <c>X-Colorfly-User</c>.</param>
    /// <param name="add">True to add, false to remove.</param>
    /// <param name="actor">Who changes the list.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The list after the change.</returns>
    Task<IReadOnlyList<string>> ChangeAdminAllowListAsync(string identifier, string userCode, bool add, Actor actor, CancellationToken ct);

    /// <summary>Runs the connection test, stores its result and audits it (UC-TEN-03).</summary>
    /// <param name="identifier">Public identifier of the tenant.</param>
    /// <param name="budget">Limit for the whole test, 5-60 s; null for the configured default.</param>
    /// <param name="actor">Who tests.</param>
    /// <param name="ct">Cancels the call.</param>
    Task<ConnectionTestReport> TestAsync(string identifier, TimeSpan? budget, Actor actor, CancellationToken ct);

    Task<IReadOnlyList<TenantSummary>> ListAsync(TenantStatusFilter filter, CancellationToken ct);

    Task<TenantDetail> GetAsync(string identifier, CancellationToken ct);
}

public enum ActorType
{
    Cli,
    AdminApi,
    System,
}

/// <param name="Name">Self-declared name or admin key id: 1-128 printable ASCII characters.</param>
/// <param name="Type">How the actor reached the registry.</param>
/// <param name="OsUser">OS user of the process, for the CLI (DR-0098).</param>
public sealed record Actor(string Name, ActorType Type, string? OsUser = null);

public enum TenantStatusFilter
{
    NotDeleted,
    Enabled,
    Disabled,
    Deleted,
    All,
}
