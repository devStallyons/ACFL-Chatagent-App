using Colorfly.Agent.Core.Conversations;
using Colorfly.Agent.Core.Privacy;
using Colorfly.Agent.Core.Results;
using Colorfly.Agent.Core.Runs;
using Colorfly.Agent.Infrastructure.Privacy;
using Colorfly.Agent.Infrastructure.Results;
using Colorfly.Agent.Infrastructure.Runs;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Colorfly.Agent.Infrastructure.Conversations;

/// <summary>Registers conversation memory, the threads of the app and stored results (E04, E03 §3.4), and the feedback about them (E08).</summary>
public static class ConversationExtensions
{
    /// <summary>
    /// Needs the key ring and audit trail of <c>AddTenantRegistry</c>, and an <see cref="IForeignReferenceLog"/>. Uses an
    /// <see cref="ISummaryWriter"/> (E05) and an <see cref="ISpecCatalogue"/> (E06) when they are registered.
    /// </summary>
    public static IServiceCollection AddConversationMemory(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        services.AddSingleton<MemoryOptionsValidator>();
        services.AddSingleton<IValidateOptions<MemoryOptions>>(sp => sp.GetRequiredService<MemoryOptionsValidator>());
        services.AddSingleton<IValidateOptions<ResultOptions>>(sp => sp.GetRequiredService<MemoryOptionsValidator>());
        services.AddSingleton<IValidateOptions<RetentionOptions>>(sp => sp.GetRequiredService<MemoryOptionsValidator>());
        services.AddOptions<MemoryOptions>().Bind(configuration.GetSection(MemoryOptions.Section)).ValidateOnStart();
        services.AddOptions<ResultOptions>().Bind(configuration.GetSection(ResultOptions.Section)).ValidateOnStart();
        services.AddOptions<RetentionOptions>().Bind(configuration.GetSection(RetentionOptions.Section)).ValidateOnStart();

        services.AddMetrics();
        services.AddSingleton<MemoryMetrics>();
        services.AddAgentDbConnections(configuration);
        services.AddSingleton<ITokenEstimator, TokenEstimator>();
        services.AddSingleton<SqlConversationStore>();
        services.AddSingleton<IConversationStore>(sp => sp.GetRequiredService<SqlConversationStore>());
        services.AddSingleton<ILastQuerySpecStore>(sp => sp.GetRequiredService<SqlConversationStore>());
        services.AddSingleton<IThreadStore, SqlThreadStore>();
        services.AddSingleton<ThreadReplay>();
        services.AddSingleton(sp => new Core.Answers.ResultPages(sp.GetRequiredService<IResultStore>(), sp.GetService<Core.AgentLoop.IAgentDataSource>()));
        services.AddSingleton<ISpecPatcher, SpecPatcher>();
        services.AddSingleton<SummaryService>();
        services.AddSingleton<ISummaryService>(sp => sp.GetRequiredService<SummaryService>());
        services.AddHostedService(sp => sp.GetRequiredService<SummaryService>());
        services.AddSingleton<ResultProtector>();
        services.AddSingleton<IPiiTokenStore, SqlPiiTokenStore>();
        services.AddSingleton<IPiiTokenizer, PiiTokenizer>();
        services.AddSingleton<IResultStore, SqlResultStore>();
        services.AddSingleton<IFeedbackStore, SqlFeedbackStore>();
        return services;
    }
}
