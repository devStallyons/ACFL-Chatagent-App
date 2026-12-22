using Colorfly.Agent.Core.Users;
using Colorfly.Agent.Infrastructure.Runs;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Colorfly.Agent.Infrastructure.Users;

/// <summary>Registers the users of the tenants (E14 §3.9).</summary>
public static class UserExtensions
{
    /// <summary>Needs <c>AddTenantRegistry</c>.</summary>
    public static IServiceCollection AddTenantUsers(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        services.AddAgentDbConnections(configuration);
        services.AddSingleton<TenantUserStore>();
        services.AddSingleton<IUserGate>(sp => sp.GetRequiredService<TenantUserStore>());
        services.AddSingleton<ITenantUserAdmin, TenantUserAdmin>();
        return services;
    }
}
