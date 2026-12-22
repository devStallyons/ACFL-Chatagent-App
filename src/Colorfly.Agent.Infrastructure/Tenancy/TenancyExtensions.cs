using Colorfly.Agent.Core.Audit;
using Colorfly.Agent.Core.Tenancy;
using Colorfly.Agent.Infrastructure.Audit;
using Colorfly.Agent.Infrastructure.Catalogues;
using Colorfly.Agent.Infrastructure.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Colorfly.Agent.Infrastructure.Tenancy;

/// <summary>Registers the tenant registry and what belongs to it (E02).</summary>
public static class TenancyExtensions
{
    /// <summary>The registry file, its keys and the audit trail: what the CLI and the API both need.</summary>
    /// <param name="services">Service collection.</param>
    /// <param name="configuration">Read now for the key ring, later for the options.</param>
    /// <param name="migrateRegistry">Creates and upgrades the registry file at a path.</param>
    /// <param name="instanceId">Name of this process in the audit trail.</param>
    public static IServiceCollection AddTenantRegistry(
        this IServiceCollection services, IConfiguration configuration, Action<string> migrateRegistry, Func<IServiceProvider, string> instanceId)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        services.AddSingleton<TenancyOptionsValidator>();
        services.AddSingleton<IValidateOptions<RegistryOptions>>(sp => sp.GetRequiredService<TenancyOptionsValidator>());
        services.AddSingleton<IValidateOptions<TenancyOptions>>(sp => sp.GetRequiredService<TenancyOptionsValidator>());
        services.AddSingleton<IValidateOptions<TenantDbOptions>>(sp => sp.GetRequiredService<TenancyOptionsValidator>());
        services.AddOptions<RegistryOptions>().Bind(configuration.GetSection(RegistryOptions.Section)).ValidateOnStart();
        services.AddOptions<TenancyOptions>().Bind(configuration.GetSection(TenancyOptions.Section)).ValidateOnStart();
        services.AddOptions<TenantDbOptions>().Bind(configuration.GetSection(TenantDbOptions.Section)).ValidateOnStart();
        services.AddOptions<SecretPepperOptions>().Bind(configuration.GetSection(SecretPepperOptions.Section));

        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<IAuditLog>(sp => new SqlAuditLog(
            configuration.GetConnectionString("AgentDb"), instanceId(sp), sp.GetRequiredService<TimeProvider>(), AuditOptions.ModeOf(configuration)));
        services.AddSingleton(new RegistryMigration(migrateRegistry));
        services.AddSingleton<RegistryStore>();
        services.AddSingleton<SecretHasher>();
        services.AddSingleton<ISecretVerifier, SecretVerifier>();
        KeyRing.AddTo(services, configuration);
        services.AddSingleton<CredentialProtector>();
        services.AddSingleton<IReferencedObjects>(new CatalogueObjects(configuration[DataFolder.Setting] ?? DataFolder.Default));
        services.AddSingleton<TenantConnectionTester>();
        services.AddSingleton<ITenantConnectionTester>(sp => sp.GetRequiredService<TenantConnectionTester>());
        services.AddSingleton<ITenantAdmin, TenantAdmin>();
        services.AddSingleton<IRegistryBackup, RegistryBackup>();
        services.AddSingleton<IRolePolicyAdmin>(sp => (IRolePolicyAdmin)sp.GetRequiredService<ITenantAdmin>()); // the same registry changes (E14 §3.11)
        return services;
    }

    /// <summary>The registry in memory and the connections to the tenant databases, for a process that serves requests.</summary>
    public static IServiceCollection AddTenantRuntime(this IServiceCollection services)
    {
        services.AddMetrics();
        services.AddSingleton<TenancyMetrics>();
        services.AddSingleton<TenantRegistry>();
        services.AddSingleton<ITenantRegistry>(sp => sp.GetRequiredService<TenantRegistry>());
        services.AddSingleton<TenantDb>();
        services.AddSingleton<ITenantDb>(sp => sp.GetRequiredService<TenantDb>());
        services.AddSingleton<ITenantChangeListener>(sp => sp.GetRequiredService<TenantDb>());
        services.AddHostedService<RegistryCacheService>();
        return services;
    }
}
