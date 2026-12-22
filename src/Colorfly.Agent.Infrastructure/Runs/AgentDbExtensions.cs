using System.Globalization;
using Colorfly.Agent.Core.Audit;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Colorfly.Agent.Infrastructure.Runs;

/// <summary>Registers the connections to the agent database once, whichever module asks first (FR-SEC-009).</summary>
public static class AgentDbExtensions
{
    /// <summary>Connection string of the runtime login <c>colorfly_app</c>.</summary>
    public const string AppConnection = "AgentDb";

    /// <summary>Optional connection string of the login <c>colorfly_ops</c> for the system connection.</summary>
    public const string OpsConnection = "AgentDbOps";

    /// <summary>
    /// Seconds between two audit events of one job on the system connection; 0 audits every use. A job that polls
    /// several times a minute would otherwise fill the audit trail.
    /// </summary>
    public const string AuditIntervalSetting = "Colorfly:Security:SystemConnectionAuditSeconds";

    private const int DefaultAuditSeconds = 60;

    /// <summary>Adds <see cref="IAgentDbConnectionFactory"/>; the system connection is audited through <see cref="IAuditLog"/>.</summary>
    public static IServiceCollection AddAgentDbConnections(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IAgentDbConnectionFactory>(sp => new AgentDbConnectionFactory(
            configuration.GetConnectionString(AppConnection),
            configuration.GetConnectionString(OpsConnection),
            sp.GetService<IAuditLog>,
            TimeSpan.FromSeconds(AuditSeconds(configuration)),
            sp.GetRequiredService<TimeProvider>()));
        services.TryAddSingleton(sp => new AgentDatabase(sp.GetRequiredService<IAgentDbConnectionFactory>()));
        return services;
    }

    private static int AuditSeconds(IConfiguration configuration) =>
        int.TryParse(configuration[AuditIntervalSetting], NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
            ? seconds
            : DefaultAuditSeconds;
}
