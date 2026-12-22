using Colorfly.Agent.Core.Admin;
using Colorfly.Agent.Infrastructure.Runs;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Colorfly.Agent.Infrastructure.Admin;

/// <summary>Registers what the admin API and the CLI share (E14): admin keys, job state and idempotency keys.</summary>
public static class AdminExtensions
{
    /// <summary>Needs <c>AddTenantRegistry</c>: the keys live in the registry file and their changes in the audit trail.</summary>
    /// <param name="services">Service collection.</param>
    /// <param name="configuration">Settings, section <c>Admin</c> and <c>ConnectionStrings:AgentDb</c>.</param>
    /// <param name="pepperRequired">Refuse to start without <c>Admin:KeyPepper</c>; true outside Development.</param>
    public static IServiceCollection AddAdministration(this IServiceCollection services, IConfiguration configuration, bool pepperRequired)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        services.AddSingleton<IValidateOptions<AdminOptions>>(new AdminOptionsValidator(pepperRequired));
        services.AddOptions<AdminOptions>().Bind(configuration.GetSection(AdminOptions.Section)).ValidateOnStart();
        services.TryAddSingleton(TimeProvider.System);
        services.AddAgentDbConnections(configuration);
        services.AddSingleton<IAdminKeyStore, AdminKeyStore>();
        services.AddSingleton<IJobMonitor, HangfireJobMonitor>();
        services.AddSingleton<IIdempotencyStore, SqlIdempotencyStore>();
        return services;
    }
}
