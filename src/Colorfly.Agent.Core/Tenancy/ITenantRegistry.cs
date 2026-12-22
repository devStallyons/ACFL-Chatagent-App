using System.Diagnostics.CodeAnalysis;

namespace Colorfly.Agent.Core.Tenancy;

/// <summary>The registry as held in memory (E02 §5.4, §7.3). No call does any I/O.</summary>
public interface ITenantRegistry
{
    /// <summary>Finds a tenant by its public identifier, in any status. Unknown or malformed identifiers give false.</summary>
    bool TryResolve(string identifier, [NotNullWhen(true)] out TenantEntry? entry);

    /// <summary>Finds a tenant by its internal id, in any status; for jobs and schedules.</summary>
    bool TryGetById(Guid tenantId, [NotNullWhen(true)] out TenantEntry? entry);

    /// <summary>Generation of the snapshot; 0 while nothing is loaded.</summary>
    long Generation { get; }

    /// <summary>When the snapshot was last known to be current; <see cref="DateTimeOffset.MinValue"/> while nothing is loaded.</summary>
    DateTimeOffset LastRefreshUtc { get; }
}
