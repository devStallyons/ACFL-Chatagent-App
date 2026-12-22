using Colorfly.Agent.Migrations;

namespace Colorfly.Agent.Api.Hosting;

/// <summary>Registers the work before Ready (E01 §8.1).</summary>
public static class StartupExtensions
{
    public static IServiceCollection AddAgentStartup(this IServiceCollection services)
    {
        services.AddSingleton<IMigrationRunner>(_ => new DbUpMigrationRunner(MigrationOptions.Default));
        services.AddSingleton<InstanceStartup>();
        services.AddHostedService(sp => sp.GetRequiredService<InstanceStartup>());
        return services;
    }
}
