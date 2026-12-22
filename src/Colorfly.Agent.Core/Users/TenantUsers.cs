using Colorfly.Agent.Core.Runs;
using Colorfly.Agent.Core.Tenancy;

namespace Colorfly.Agent.Core.Users;

public enum TenantUserStatus
{
    Active,
    Blocked,
}

/// <summary>A user the agent has answered (E14 §3.9).</summary>
/// <param name="UserId">User code or dealer code.</param>
/// <param name="LastRole">Role of the last run.</param>
/// <param name="FirstSeenAt">Start of the first run.</param>
/// <param name="LastSeenAt">Start of the last run.</param>
/// <param name="Status">Whether the user may ask.</param>
/// <param name="Runs30Days">Runs of the last 30 days, without those of an evaluation.</param>
/// <param name="Clients">Kinds of apps of these runs, for example <c>android, web</c>; null without a run.</param>
public sealed record TenantUser(
    string UserId, string LastRole, DateTimeOffset FirstSeenAt, DateTimeOffset LastSeenAt, TenantUserStatus Status, int Runs30Days, string? Clients)
{
    public string? BlockedReason { get; init; }

    public string? BlockedBy { get; init; }

    public DateTimeOffset? BlockedAt { get; init; }
}

/// <summary>Asked before every request of a user.</summary>
public interface IUserGate
{
    /// <exception cref="RunStoreException">The agent database cannot be used.</exception>
    Task<bool> IsBlockedAsync(TenantUserContext caller, CancellationToken ct);
}

/// <summary>Lists the users of a tenant, and blocks or unblocks them. Both changes are audited.</summary>
public interface ITenantUserAdmin
{
    public const int MaxReason = 500;

    /// <param name="tenant">The tenant.</param>
    /// <param name="status">Only users with this status.</param>
    /// <param name="role">Only users with this last role.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <exception cref="TenantAdminException">The agent database cannot be used.</exception>
    Task<IReadOnlyList<TenantUser>> ListAsync(TenantContext tenant, TenantUserStatus? status, string? role, CancellationToken ct);

    /// <summary>Takes effect with the next request. Blocking a blocked user changes the reason.</summary>
    /// <exception cref="TenantAdminException">The reason is missing or too long, the user is not known, or the agent database cannot be used.</exception>
    Task<TenantUser> BlockAsync(TenantContext tenant, string userId, string reason, Actor actor, CancellationToken ct);

    /// <exception cref="TenantAdminException">The user is not known or not blocked, or the agent database cannot be used.</exception>
    Task<TenantUser> UnblockAsync(TenantContext tenant, string userId, Actor actor, CancellationToken ct);
}
