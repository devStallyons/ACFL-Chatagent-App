using Colorfly.Agent.Catalogue;
using Colorfly.Agent.Core.AgentLoop;
using Colorfly.Agent.Core.Answers;
using Colorfly.Agent.Core.Audit;
using Colorfly.Agent.Core.Catalogues;
using Colorfly.Agent.Core.Conversations;
using Colorfly.Agent.Core.Hosting;
using Colorfly.Agent.Core.Language;
using Colorfly.Agent.Core.Llm;
using Colorfly.Agent.Core.Results;
using Colorfly.Agent.Core.Runs;
using Colorfly.Agent.Core.Tools;
using Colorfly.Agent.Infrastructure.Cost;
using Colorfly.Agent.Infrastructure.Llm;
using Colorfly.Agent.Infrastructure.Tenancy;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Colorfly.Agent.Infrastructure.AgentLoop;

/// <summary>Registers the agent core (E05).</summary>
public static class AgentCoreExtensions
{
    /// <summary>Environment variable with the key of the Claude API.</summary>
    public const string ApiKeySetting = "ANTHROPIC_API_KEY";

    /// <summary>
    /// Needs the registry of <c>AddTenantRegistry</c>, the memory of <c>AddConversationMemory</c> and the usage of
    /// <c>AddCostControl</c>. Every <see cref="IToolBackend"/> that is registered, before or after, gives the model the
    /// tool of its name. Without an API key there is no <see cref="IAgentRunner"/>, and the service starts all the same.
    /// </summary>
    public static IServiceCollection AddAgentCore(this IServiceCollection services, IConfiguration configuration, IHostEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(environment);
        var apiKey = configuration[ApiKeySetting]?.Trim() is { Length: > 0 } key ? key : null;
        var mustAttest = apiKey is not null && !environment.IsDevelopment();
        AddSettings<LlmOptions>(services, configuration, LlmOptions.Section, options => options.FindProblem()
            ?? (options.UsesDevelopmentModel && !environment.IsDevelopment()
                ? $"{LlmOptions.Section}:DevelopmentModel is only for Development; the agent uses no other model than {ModelId.Required} (DR-0065)."
                : null)
            ?? (mustAttest && !options.ClaudeApi.ZdrAttested
                ? $"{LlmOptions.Section}:ClaudeApi:ZdrAttested must be true: confirm that the organisation of the key has zero data retention."
                : null));
        AddSettings<LoopOptions>(services, configuration, LoopOptions.Section, options => options.FindProblem());
        AddSettings<InterpretationOptions>(services, configuration, InterpretationOptions.Section, options => options.FindProblem());
        AddSettings<AnswerOptions>(services, configuration, AnswerOptions.Section, options => options.FindProblem());
        services.AddOptions<AgentDataOptions>().Bind(configuration.GetSection(AgentDataOptions.Section));
        services.AddHostedService(sp => new AgentCoreStartup(
            sp.GetService<IAgentDataSource>(),
            sp.GetServices<IToolBackend>(),
            sp.GetRequiredService<IOptions<LlmOptions>>(),
            sp.GetRequiredService<ILogger<AgentCoreStartup>>()));
        services.AddSingleton(sp => new ModelSwitch(
            sp.GetRequiredService<IOptions<LlmOptions>>().Value,
            environment.IsDevelopment() ? PricedModels(sp) : []));
        if (apiKey is null)
        {
            return services;
        }

        services.AddSingleton<IAgentDataSource>(sp => new AgentDataFiles(
            configuration["Colorfly:DataRoot"] ?? "/app/data",
            sp.GetRequiredService<IOptions<AgentDataOptions>>().Value,
            sp.GetRequiredService<IDataFileVersions>(),
            apiKey,
            sp.GetService<ICatalogue>()));
        services.AddSingleton<IProtectedNames>(sp => new ProtectedNames(
            sp.GetRequiredService<TenantRegistry>(), configuration.GetConnectionString("AgentDb")));
        services.AddSingleton<OutputGuard>();
        services.AddSingleton(sp => new ToolRegistry(sp.GetServices<IToolBackend>()));
        services.AddSingleton<IAnswerComposer>(sp => new AnswerComposer(
            sp.GetRequiredService<IResultStore>(),
            sp.GetRequiredService<IAgentDataSource>(),
            sp.GetRequiredService<IAuditLog>(),
            sp.GetRequiredService<IOptions<AnswerOptions>>().Value,
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<AnswerComposer>>(),
            sp.GetService<IChartPictures>())); // AddExports registers it
        services.AddSingleton<ILlmCallStore, SqlLlmCallStore>();
        services.AddSingleton<IChatClient>(sp =>
        {
            var options = sp.GetRequiredService<IOptions<LlmOptions>>().Value;
            var time = sp.GetRequiredService<TimeProvider>();
            return new ResilientChatClient(
                CreateRoute(apiKey, options, time),
                options,
                new LlmBreaker(options.Breaker, time),
                sp.GetRequiredService<ILlmCallStore>(),
                time,
                sp.GetRequiredService<ILogger<ResilientChatClient>>());
        });
        services.AddSingleton<ISummaryWriter>(sp => new SummaryWriter(
            sp.GetRequiredService<IChatClient>(),
            sp.GetRequiredService<IAgentDataSource>(),
            sp.GetRequiredService<OutputGuard>(),
            sp.GetRequiredService<IAuditLog>(),
            sp.GetRequiredService<IOptions<LlmOptions>>().Value,
            sp.GetRequiredService<ModelSwitch>()));
        services.AddSingleton<IAgentRunner>(sp => new AgentRunner(
            new(
                sp.GetRequiredService<IChatClient>(),
                sp.GetRequiredService<IAgentDataSource>(),
                sp.GetRequiredService<ToolRegistry>(),
                sp.GetRequiredService<IConversationStore>(),
                sp.GetRequiredService<ILastQuerySpecStore>(),
                sp.GetRequiredService<IResultStore>(),
                sp.GetRequiredService<ITokenEstimator>(),
                sp.GetRequiredService<OutputGuard>(),
                sp.GetRequiredService<IAnswerComposer>(),
                sp.GetRequiredService<IAuditLog>(),
                sp.GetRequiredService<IOptions<LlmOptions>>().Value,
                sp.GetRequiredService<IOptions<LoopOptions>>().Value,
                sp.GetRequiredService<IOptions<InterpretationOptions>>().Value,
                sp.GetRequiredService<TimeProvider>())
            {
                CatalogueNotes = sp.GetService<ITenantCatalogueNotes>(),
                DataDates = sp.GetService<IDataDatesPrefetch>(),
                Pii = sp.GetRequiredService<Core.Privacy.IPiiTokenizer>(),
                PendingExports = sp.GetService<Core.Exports.IPendingExports>(),
                Models = sp.GetRequiredService<ModelSwitch>(),
            },
            sp.GetRequiredService<ILogger<AgentRunner>>()));
        return services;
    }

    /// <summary>
    /// What the model switch of Development offers: the product model and the models for development that have a price
    /// today, so that no call looks free and every budget holds.
    /// </summary>
    private static string[] PricedModels(IServiceProvider sp)
    {
        var today = IndiaTime.DateOf(sp.GetRequiredService<TimeProvider>().GetUtcNow());
        var prices = sp.GetRequiredService<IOptions<CostOptions>>().Value.Prices;
        return [.. ((IEnumerable<string>)[ModelId.Required, .. ModelId.ForDevelopment])
            .Where(model => prices.Any(price => price.ModelId == model && price.EffectiveFrom <= today))];
    }

    /// <summary>The place for a second route: an adapter that takes and gives the same messages (DR-0065).</summary>
    private static ClaudeChatClient CreateRoute(string apiKey, LlmOptions options, TimeProvider time) => options.Route switch
    {
        LlmRoute.ClaudeApi => new(apiKey, options, time),
        _ => throw new InvalidOperationException($"{LlmOptions.Section}:Route has no adapter."),
    };

    private static void AddSettings<T>(IServiceCollection services, IConfiguration configuration, string section, Func<T, string?> findProblem)
        where T : class
    {
        services.AddSingleton<IValidateOptions<T>>(new SettingsValidator<T>(findProblem));
        services.AddOptions<T>().Bind(configuration.GetSection(section)).ValidateOnStart();
    }

    private sealed class SettingsValidator<T>(Func<T, string?> findProblem) : IValidateOptions<T>
        where T : class
    {
        public ValidateOptionsResult Validate(string? name, T options) =>
            findProblem(options) is { } problem ? ValidateOptionsResult.Fail(problem) : ValidateOptionsResult.Success;
    }
}

/// <summary>
/// Reads the data files when the process starts: a wrong file stops the start, not the first question. Without an API key
/// it only says so.
/// </summary>
internal sealed partial class AgentCoreStartup(
    IAgentDataSource? files, IEnumerable<IToolBackend> backends, IOptions<LlmOptions> llm, ILogger<AgentCoreStartup> logger)
    : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (files is null)
        {
            LogNoKey(AgentCoreExtensions.ApiKeySetting);
            return Task.CompletedTask;
        }

        var data = files.Current;
        var names = backends.Select(backend => backend.Name).ToList();
        if (names.Find(name => !data.Tools.Any(tool => tool.Name == name)) is { } unknown)
        {
            throw new InvalidOperationException($"The tool {unknown} has a backend but is not in tools/manifest.yaml.");
        }

        if (llm.Value.UsesDevelopmentModel)
        {
            LogDevelopmentModel(llm.Value.ModelInUse, ModelId.Required);
        }

        LogReady(llm.Value.ModelInUse, data.PromptVersion, data.ToolManifestVersion, data.CatalogueVersion, names.Count);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    [LoggerMessage(EventId = 5008, EventName = "agent.no_api_key", Level = LogLevel.Warning, Message = "{setting} is not set: the agent cannot answer questions")]
    private partial void LogNoKey(string setting);

    [LoggerMessage(EventId = 5012, EventName = "agent.development_model", Level = LogLevel.Warning, Message = "The answers come from {model}, a model for development, and say nothing about the quality of {required}")]
    private partial void LogDevelopmentModel(string model, string required);

    [LoggerMessage(EventId = 5009, EventName = "agent.core_ready", Level = LogLevel.Information, Message = "The agent core uses {model}, prompt {promptVersion}, tools {toolsVersion}, catalogue {catalogueVersion} and {backends} tool backends")]
    private partial void LogReady(string model, string promptVersion, string toolsVersion, string catalogueVersion, int backends);
}
