using Colorfly.Agent.Core.Hosting;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Colorfly.Agent.Api.Hosting;

/// <summary>Registers the graceful shutdown (UC-OPS-07, E01 §7.6).</summary>
public static class ShutdownExtensions
{
    public static IServiceCollection AddAgentShutdown(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        services.Configure<HostOptions>(configuration.GetSection("HostOptions"));
        services.AddSingleton<IValidateOptions<ShutdownOptions>, ShutdownOptionsValidator>();
        services.AddOptions<ShutdownOptions>().Bind(configuration.GetSection(ShutdownOptions.Section)).ValidateOnStart();

        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<ShutdownCoordinator>();
        services.AddSingleton<IShutdownCoordinator>(sp => sp.GetRequiredService<ShutdownCoordinator>());
        services.AddHostedService<RunDrainService>();
        return services;
    }
}
