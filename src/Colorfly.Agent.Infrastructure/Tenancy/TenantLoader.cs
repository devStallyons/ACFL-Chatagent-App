using Colorfly.Agent.Core.Tenancy;

namespace Colorfly.Agent.Infrastructure.Tenancy;

/// <summary>Reads the registry once, for a process without <see cref="RegistryCacheService"/> such as the CLI.</summary>
public sealed class TenantLoader
{
    private readonly RegistryStore store;
    private readonly TenantRegistry registry;

    internal TenantLoader(RegistryStore store, TenantRegistry registry)
    {
        this.store = store;
        this.registry = registry;
    }

    /// <summary>The tenant, ready for queries on its database.</summary>
    /// <param name="identifier">Public identifier.</param>
    /// <exception cref="TenantAdminException">There is no enabled tenant with this identifier, or the registry cannot be read.</exception>
    public TenantContext Load(string identifier)
    {
        Read();

        if (!registry.TryResolve(identifier, out var entry) || entry.Status == TenantStatus.Deleted)
        {
            throw new TenantAdminException(TenantAdminError.NotFound, "There is no tenant with this identifier.");
        }

        return entry.Status == TenantStatus.Enabled
            ? TenantContext.ForBackgroundWork(entry)
            : throw new TenantAdminException(TenantAdminError.Conflict, "The tenant is not enabled.");
    }

    /// <summary>Every enabled tenant, by identifier.</summary>
    /// <exception cref="TenantAdminException">The registry cannot be read.</exception>
    public IReadOnlyList<TenantContext> LoadEnabled()
    {
        Read();
        return
        [
            .. registry.Entries.Where(entry => entry.Status == TenantStatus.Enabled)
                .OrderBy(entry => entry.Identifier, StringComparer.Ordinal)
                .Select(TenantContext.ForBackgroundWork),
        ];
    }

    private void Read()
    {
        try
        {
            var (generation, rows) = store.ReadAll();
            registry.Replace(generation, rows.Select(row => row.ToEntry(generation)));
        }
        catch (RegistryException ex)
        {
            throw new TenantAdminException(TenantAdminError.RegistryUnavailable, ex.Message);
        }
    }
}
