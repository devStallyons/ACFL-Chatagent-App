using Colorfly.Agent.Core.AgentLoop;
using Colorfly.Agent.Core.Queries;
using Colorfly.Agent.Core.Tools;
using Colorfly.Agent.Infrastructure.Hosting;
using Colorfly.Agent.SqlGuard;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Colorfly.Agent.Infrastructure.Queries;

/// <summary>Registers the queries on tenant databases and the tool for SQL of the model (E07).</summary>
public static class TenantQueryExtensions
{
    /// <summary>
    /// Needs the tenant databases of <c>AddTenantRuntime</c> and the stores of <c>AddConversationMemory</c>. The data files
    /// are read at the first use, or at the start when the agent core is on.
    /// </summary>
    public static IServiceCollection AddTenantQueries(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        services.AddSingleton(new DataFolder(configuration[DataFolder.Setting] ?? DataFolder.Default));
        services.AddSingleton<AiViewsFile>();
        services.AddSingleton<IAiViews>(sp => sp.GetRequiredService<AiViewsFile>());
        services.AddSingleton<IGuardPolicySource, GuardPolicyFiles>();
        services.AddSingleton<TSqlGuard>();
        services.AddSingleton<ICompiledSqlCheck>(sp => sp.GetRequiredService<TSqlGuard>());
        services.AddSingleton<IValidateOptions<QueryOptions>, QueryOptionsValidator>();
        services.AddOptions<QueryOptions>().Bind(configuration.GetSection(QueryOptions.Section)).ValidateOnStart();
        services.AddMetrics();
        services.AddSingleton<QueryMetrics>();
        services.AddSingleton<QueryExecutionStore>();
        services.AddSingleton<TenantQueryRunner>();
        services.AddSingleton<TenantQueryExecutor>();
        services.AddSingleton<ITenantQueryExecutor>(sp => sp.GetRequiredService<TenantQueryExecutor>());
        services.AddSingleton<Tier3Pipeline>();
        services.AddSingleton<IToolBackend, GuardedSqlTool>();
        services.AddSingleton<ITier3ContextBuilder, Tier3ContextBuilder>();
        services.AddHostedService(sp => new TenantQueryStartup(
            sp.GetService<IAgentDataSource>() is not null, sp.GetRequiredService<AiViewsFile>(), sp.GetRequiredService<TSqlGuard>(),
            sp.GetRequiredService<ITier3ContextBuilder>(), sp.GetRequiredService<ILogger<TenantQueryStartup>>()));
        return services;
    }
}
