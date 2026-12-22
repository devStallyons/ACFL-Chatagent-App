using Colorfly.Agent.Core.Runs;
using Colorfly.Agent.Core.Scope;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Colorfly.Agent.Infrastructure.Scope;

/// <summary>Registers the row scope of the users (E15 §3.13).</summary>
public static class ScopeExtensions
{
    /// <summary>
    /// Needs <c>AddTenantQueries</c>. Preconditions run in the order of their registration, so
    /// <c>AddCostControl</c> has to come before this.
    /// </summary>
    public static IServiceCollection AddRowScope(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddScopeResolver(configuration);
        services.AddSingleton<IRunPrecondition, ScopePrecondition>();
        return services;
    }

    /// <summary>Only the resolver, for the administration. Needs <c>AddCatalogueAdministration</c> or <c>AddTenantQueries</c>.</summary>
    public static IServiceCollection AddScopeResolver(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        services.AddSingleton<IValidateOptions<ScopeOptions>, ScopeOptionsValidator>();
        services.AddOptions<ScopeOptions>().Bind(configuration.GetSection(ScopeOptions.Section)).ValidateOnStart();
        services.AddSingleton<IScopeResolver, ScopeResolver>();
        return services;
    }
}
