using Colorfly.Agent.Core.Audit;
using Colorfly.Agent.Core.Cost;
using Colorfly.Agent.Core.Llm;
using Colorfly.Agent.Core.Runs;
using Colorfly.Agent.Infrastructure.Audit;
using Colorfly.Agent.Infrastructure.Privacy;
using Colorfly.Agent.Infrastructure.Runs;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Colorfly.Agent.Infrastructure.Cost;

/// <summary>Registers cost, usage and budget (E13).</summary>
public static class CostExtensions
{
    /// <summary>
    /// Needs <c>AddTenantRegistry</c>. Preconditions run in the order of their registration, and the budget comes first:
    /// call this before <c>AddRowScope</c>.
    /// </summary>
    public static IServiceCollection AddCostControl(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        services.AddSingleton<IValidateOptions<CostOptions>>(sp => new CostOptionsValidator(
            sp.GetRequiredService<TimeProvider>(), configuration[$"{LlmOptions.Section}:{nameof(LlmOptions.DevelopmentModel)}"]));
        services.AddOptions<CostOptions>().Bind(configuration.GetSection(CostOptions.Section)).ValidateOnStart();
        services.AddMetrics();
        services.AddSingleton<CostMetrics>();
        services.AddUsageReports(configuration);
        services.AddSingleton<BudgetMonitor>();
        services.AddSingleton<IUsageRecorder>(sp => sp.GetRequiredService<BudgetMonitor>());
        services.AddSingleton<IUsageReconciler, UsageReconciler>();
        services.AddSingleton<IRunPrecondition, BudgetPrecondition>();
        return services;
    }

    /// <summary>Reading usage, prices and run records, for the administration.</summary>
    public static IServiceCollection AddUsageReports(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        services.AddAgentDbConnections(configuration);
        services.AddSingleton<UsageStore>();
        services.AddSingleton<IUsageReport>(sp => sp.GetRequiredService<UsageStore>());
        services.AddErasedUsers(configuration);
        services.AddSingleton<IAuditReader, SqlAuditReader>();
        services.TryAddSingleton<IRunStatsReader, SqlRunStatsReader>();
        return services;
    }
}
