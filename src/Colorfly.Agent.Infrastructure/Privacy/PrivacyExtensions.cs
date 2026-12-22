using Colorfly.Agent.Core.Privacy;
using Colorfly.Agent.Infrastructure.Runs;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Colorfly.Agent.Infrastructure.Privacy;

/// <summary>Registers the erasure of users (E15 UC-SEC-11) and the pseudonyms that the audit readers show.</summary>
public static class PrivacyExtensions
{
    /// <summary>Needs the audit trail of <c>AddTenantRegistry</c>.</summary>
    public static IServiceCollection AddUserErasure(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddErasedUsers(configuration);
        services.TryAddSingleton<IUserEraser, UserEraser>();
        return services;
    }

    /// <summary>The register of erased users and their pseudonyms, for the readers of the audit trail.</summary>
    internal static IServiceCollection AddErasedUsers(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        services.AddOptions<PrivacyOptions>().Bind(configuration.GetSection(PrivacyOptions.Section));
        services.AddAgentDbConnections(configuration);
        services.TryAddSingleton<UserPseudonyms>();
        services.TryAddSingleton<ErasureStore>();
        services.TryAddSingleton<ErasedUsers>();
        return services;
    }
}
