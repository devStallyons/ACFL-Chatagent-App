using Colorfly.Agent.Core.Audit;
using Colorfly.Agent.Infrastructure.Runs;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Colorfly.Agent.Infrastructure.Audit;

/// <summary>Registers the tamper evidence of the audit trail (E13 BR-AUD-E13-05/06). The audit log itself comes with the registry.</summary>
public static class AuditExtensions
{
    /// <summary><see cref="IAuditIntegrity"/>, and for the service its daily and weekly jobs.</summary>
    public static IServiceCollection AddAuditIntegrity(this IServiceCollection services, IConfiguration configuration, bool jobs)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        services.AddOptions<AuditOptions>().Bind(configuration.GetSection(AuditOptions.Section));
        services.AddAgentDbConnections(configuration);
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IAuditIntegrity, SqlAuditIntegrity>();
        if (jobs)
        {
            services.AddHostedService<AuditIntegrityJobs>();
        }

        return services;
    }
}
