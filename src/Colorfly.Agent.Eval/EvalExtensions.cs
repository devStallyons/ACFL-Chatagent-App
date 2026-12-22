using System.Security.Cryptography;
using Colorfly.Agent.Core.AgentLoop;
using Colorfly.Agent.Core.Audit;
using Colorfly.Agent.Core.Conversations;
using Colorfly.Agent.Core.Cost;
using Colorfly.Agent.Core.Hosting;
using Colorfly.Agent.Core.Llm;
using Colorfly.Agent.Core.Runs;
using Colorfly.Agent.Core.Tenancy;
using Colorfly.Agent.Eval.Golden;
using Colorfly.Agent.Eval.Running;
using Colorfly.Agent.Eval.Scoring;
using Colorfly.Agent.Infrastructure.AgentLoop;
using Colorfly.Agent.Infrastructure.Catalogues;
using Colorfly.Agent.Infrastructure.Conversations;
using Colorfly.Agent.Infrastructure.Cost;
using Colorfly.Agent.Infrastructure.Exports;
using Colorfly.Agent.Infrastructure.Hosting;
using Colorfly.Agent.Infrastructure.Queries;
using Colorfly.Agent.Infrastructure.Runs;
using Colorfly.Agent.Infrastructure.Scope;
using Colorfly.Agent.Infrastructure.Tenancy;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Colorfly.Agent.Eval;

/// <summary>What answers the questions of an evaluation.</summary>
/// <param name="StandInFile">Script of the stand-in; null for none.</param>
/// <param name="CallsModel">True only for a real run. Otherwise nothing that could call the model is created.</param>
public sealed record EvalModel(string? StandInFile, bool CallsModel)
{
    public static readonly EvalModel Real = new(null, true);

    /// <summary>For the references alone.</summary>
    public static readonly EvalModel None = new(null, false);

    public static EvalModel StandIn(string file) => new(file, false);
}

/// <summary>Registers golden sets and evaluation (E14).</summary>
public static class EvalExtensions
{
    private const string DevelopmentModel = $"{LlmOptions.Section}:{nameof(LlmOptions.DevelopmentModel)}";

    /// <summary>Golden sets and stored evaluations. Needs the audit trail of <c>AddTenantRegistry</c>.</summary>
    public static IServiceCollection AddGoldenSets(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        services.AddAgentDbConnections(configuration);
        services.AddSingleton<IGoldenSetStore, GoldenSetStore>();
        services.AddSingleton<IEvalRunStore, EvalRunStore>();
        return services;
    }

    /// <summary>
    /// The agent as the service builds it, without HTTP and without its background work, and the runner of evaluations. For
    /// a process of its own: nothing else may be registered but the tenant registry of <c>AddTenantRegistry</c>.
    /// </summary>
    /// <param name="services">Service collection.</param>
    /// <param name="configuration">The same settings as those of the service.</param>
    /// <param name="environment">Environment.</param>
    /// <param name="build">Version of this program.</param>
    /// <param name="instanceName">Name of this process, at most 64 characters.</param>
    /// <param name="model">Who answers.</param>
    /// <exception cref="FormatException">The script of the stand-in cannot be used.</exception>
    public static IServiceCollection AddEvaluation(
        this IServiceCollection services, IConfiguration configuration, IHostEnvironment environment, IBuildInfo build, string instanceName, EvalModel model)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(model);
        services.AddSingleton(environment);
        services.AddSingleton(build);
        services.AddSingleton(new EvalInstance(instanceName));
        services.AddSingleton<IDataFileVersions>(new DataFileVersionProvider(configuration[DataFolder.Setting] ?? DataFolder.Default));
        services.AddSingleton<IForeignReferenceLog, NoForeignReferences>();

        // The same parts in the same order as in the API.
        services.AddTenantRuntime();
        services.AddSingleton(sp => new TenantLoader(sp.GetRequiredService<RegistryStore>(), sp.GetRequiredService<TenantRegistry>()));
        services.AddConversationMemory(configuration);
        services.AddTenantQueries(configuration);
        services.AddCatalogue(configuration, environment);
        services.AddCostControl(configuration);
        services.RemoveAll<IValidateOptions<CostOptions>>(); // the service stores its prices in the database, where LoadPriceAsync reads them
        services.AddRowScope(configuration);
        services.AddExports(configuration);
        services.AddSingleton<IRunStore>(sp => new SqlRunStore(sp.GetRequiredService<IAgentDbConnectionFactory>(), sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<RunRecorder>();
        services.AddSingleton<SpendMeter>();
        AddModel(services, configuration, environment, model);

        services.AddGoldenSets(configuration);
        services.AddSingleton<IValidateOptions<EvalOptions>, EvalOptionsValidator>();
        services.AddOptions<EvalOptions>().Bind(configuration.GetSection(EvalOptions.Section)).ValidateOnStart();
        services.AddSingleton<IResultSetComparer, ResultSetComparer>();
        services.AddSingleton<IGate, Gate>();
        services.AddSingleton<RunPipeline>();
        services.AddSingleton<ReferenceRunner>();
        services.AddSingleton(sp =>
        {
            var data = sp.GetRequiredService<IAgentDataSource>().Current;
            return new EvalVersions(
                model.StandInFile is null ? ModelId.Required : EvalVersions.StandIn, build.BuildSha, data.PromptVersion, data.ToolManifestVersion, data.CatalogueVersion);
        });
        services.AddSingleton<Func<IAgentRunner>>(sp => sp.GetRequiredService<IAgentRunner>);
        services.AddSingleton<IEvalRunner>(sp => ActivatorUtilities.CreateInstance<EvalRunner>(sp));
        return services;
    }

    /// <summary>Must be called before the first question: without a price nothing is asked.</summary>
    /// <exception cref="RunStoreException">The agent database cannot be used.</exception>
    /// <returns>False when the model has no price.</returns>
    public static async Task<bool> LoadPriceAsync(this IServiceProvider services, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(services);
        var today = Core.Language.IndiaTime.DateOf(services.GetRequiredService<TimeProvider>().GetUtcNow());
        var price = (await services.GetRequiredService<IUsageReport>().ReadPricesAsync(ct))
            .Where(price => price.ModelId == ModelId.Required && price.Route == CostOptionsValidator.Route && price.EffectiveFrom <= today)
            .MaxBy(price => price.EffectiveFrom);
        services.GetRequiredService<SpendMeter>().Price = price;
        return price is not null;
    }

    private static void AddModel(IServiceCollection services, IConfiguration configuration, IHostEnvironment environment, EvalModel model)
    {
        if (model.CallsModel)
        {
            // An evaluation measures the model of the product, whatever the service uses in Development.
            services.AddAgentCore(
                new ConfigurationBuilder().AddConfiguration(configuration).AddInMemoryCollection(new Dictionary<string, string?> { [DevelopmentModel] = "" }).Build(),
                environment);
            if (services.LastOrDefault(service => service.ServiceType == typeof(IChatClient)) is { ImplementationFactory: { } create } real)
            {
                services.Remove(real);
                services.AddSingleton<IChatClient>(sp => new MeteredChatClient((IChatClient)create(sp), sp.GetRequiredService<SpendMeter>()));
            }

            return;
        }

        // The key is taken out of what the agent core sees, and its client is replaced before anything can create it.
        var settings = new ConfigurationBuilder().AddConfiguration(configuration).AddInMemoryCollection(new Dictionary<string, string?>
        {
            [AgentCoreExtensions.ApiKeySetting] = $"none-{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16))}",
            [$"{LlmOptions.Section}:ClaudeApi:ZdrAttested"] = "true", // nothing is sent
            [DevelopmentModel] = "",
        }).Build();
        services.AddAgentCore(settings, environment);
        services.RemoveAll<IChatClient>();
        if (model.StandInFile is { } file)
        {
            var script = StandInScript.Read(file);
            services.AddSingleton(sp => new StandInModel(script, sp.GetRequiredService<SpendMeter>()));
            services.AddSingleton<IChatClient>(sp => sp.GetRequiredService<StandInModel>());
        }
        else
        {
            services.AddSingleton<IChatClient, NoChatClient>();
        }
    }

    private sealed class EvalOptionsValidator : IValidateOptions<EvalOptions>
    {
        public ValidateOptionsResult Validate(string? name, EvalOptions options) =>
            options.FindProblem() is { } problem ? ValidateOptionsResult.Fail(problem) : ValidateOptionsResult.Success;
    }

    /// <summary>The evaluation only uses ids it has made itself.</summary>
    private sealed class NoForeignReferences : IForeignReferenceLog
    {
        public void ForeignReference(TenantUserContext caller, string refType, string id)
        {
        }
    }
}
