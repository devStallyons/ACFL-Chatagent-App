using Colorfly.Agent.Catalogue;
using Colorfly.Agent.Catalogue.Running;
using Colorfly.Agent.Catalogue.Specs;
using Colorfly.Agent.Catalogue.Tools;
using Colorfly.Agent.Core.Admin;
using Colorfly.Agent.Core.AgentLoop;
using Colorfly.Agent.Core.Audit;
using Colorfly.Agent.Core.Catalogues;
using Colorfly.Agent.Core.Conversations;
using Colorfly.Agent.Core.Places;
using Colorfly.Agent.Core.Queries;
using Colorfly.Agent.Core.Tools;
using Colorfly.Agent.Infrastructure.Admin;
using Colorfly.Agent.Infrastructure.Hosting;
using Colorfly.Agent.Infrastructure.Places;
using Colorfly.Agent.Infrastructure.Queries;
using Colorfly.Agent.Infrastructure.Runs;
using Colorfly.Agent.Infrastructure.Tenancy;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Colorfly.Agent.Infrastructure.Catalogues;

/// <summary>Registers the report and metric catalogue and its tools (E06).</summary>
public static class CatalogueExtensions
{
    /// <summary>Needs <c>AddConversationMemory</c> and <c>AddTenantQueries</c>.</summary>
    /// <param name="services">Service collection.</param>
    /// <param name="configuration">Settings.</param>
    /// <param name="environment">Development accepts views that no DBA has reviewed.</param>
    /// <param name="ready">
    /// Completes when the agent database has been migrated; then the published versions are polled (E14 §8.3). Null polls
    /// nothing: the process keeps the version it loads first.
    /// </param>
    public static IServiceCollection AddCatalogue(
        this IServiceCollection services, IConfiguration configuration, IHostEnvironment environment, Func<IServiceProvider, Task>? ready = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(environment);
        var folder = Path.Combine(configuration[DataFolder.Setting] ?? DataFolder.Default, "catalogue");
        services.AddSingleton(sp => new CatalogueFiles(folder, environment.IsDevelopment(), sp.GetRequiredService<IAiViews>()));
        AddPublishing(services, configuration, environment.IsDevelopment());
        services.AddSingleton<ICatalogue>(sp => sp.GetRequiredService<CatalogueSource>());
        services.AddSingleton<IPublishedCatalogueVersion>(sp => sp.GetRequiredService<CatalogueSource>());
        if (ready is not null)
        {
            services.AddHostedService(sp => new CataloguePoller(
                sp.GetRequiredService<CatalogueSource>(),
                () => ready(sp),
                sp.GetRequiredService<IOptions<CatalogueOptions>>(),
                sp.GetRequiredService<TimeProvider>(),
                sp.GetRequiredService<ILogger<CataloguePoller>>(),
                sp.GetRequiredService<ExampleStore>()));
        }

        services.AddSingleton<ISpecCatalogue, SpecCatalogue>();
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<DataDayCheck>();
        services.AddSingleton<FreshnessReader>();
        services.AddSingleton<IDataDatesPrefetch>(sp => sp.GetRequiredService<FreshnessReader>());
        services.AddSingleton<QueryRunner>();
        services.AddSingleton<IToolBackend, SearchCatalogueTool>();
        services.AddSingleton<IToolBackend, AnswerWithReportTool>();
        services.AddSingleton<IToolBackend, QueryMetricTool>();
        services.AddSingleton<IToolBackend, LookupValuesTool>();
        services.AddSingleton<IToolBackend, RefineLastQueryTool>();
        services.AddSingleton<IToolBackend, ExplainLastAnswerTool>(); // needs AddConversationMemory for the stored answer
        services.AddPlaceAliases(configuration);
        services.AddHostedService(sp => new CatalogueStartup(
            sp.GetService<IAgentDataSource>() is not null, sp.GetRequiredService<CatalogueFiles>(), sp.GetRequiredService<ILogger<CatalogueStartup>>()));
        return services;
    }

    /// <summary>
    /// What the CLI needs: the checks of the catalogue and the place names of a tenant. Needs <c>AddTenantRegistry</c> and
    /// <c>AddTenantRuntime</c>, whose registry <see cref="TenantLoader"/> fills.
    /// </summary>
    public static IServiceCollection AddCatalogueAdministration(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        services.AddSingleton(sp => new TenantLoader(sp.GetRequiredService<RegistryStore>(), sp.GetRequiredService<TenantRegistry>()));
        services.AddSingleton<TenantQueryRunner>();
        services.AddSingleton(sp => new CatalogueValidator(sp.GetRequiredService<TenantQueryRunner>(), sp.GetRequiredService<IAuditLog>()));
        services.TryAddSingleton(TimeProvider.System);
        var development = string.Equals(
            configuration["ASPNETCORE_ENVIRONMENT"] ?? configuration["DOTNET_ENVIRONMENT"], "Development", StringComparison.OrdinalIgnoreCase);
        var root = configuration[DataFolder.Setting] ?? DataFolder.Default;
        services.AddSingleton(_ => new CatalogueFiles(
            Path.Combine(root, "catalogue"), development, new AiViewsFile(new DataFolder(Path.Combine(root, "catalogue")), AiViewsFile.Path)));
        AddPublishing(services, configuration, development);
        return services.AddPlaceAliases(configuration);
    }

    /// <summary>Versions, overrides and their admin services (E14 §3.3): the same in the service and the CLI.</summary>
    private static void AddPublishing(IServiceCollection services, IConfiguration configuration, bool development)
    {
        services.AddSingleton<IValidateOptions<CatalogueOptions>, CatalogueOptionsValidator>();
        services.AddOptions<CatalogueOptions>().Bind(configuration.GetSection(CatalogueOptions.Section)).ValidateOnStart();
        var hasDatabase = !string.IsNullOrWhiteSpace(configuration.GetConnectionString("AgentDb"));
        services.AddAgentDbConnections(configuration);
        services.AddSingleton<CatalogueVersionStore>();
        services.AddSingleton<CatalogueOverrideStore>();
        services.AddSingleton(sp => new CatalogueSource(
            sp.GetRequiredService<CatalogueFiles>(),
            hasDatabase ? sp.GetRequiredService<CatalogueVersionStore>() : null,
            development,
            sp.GetRequiredService<IOptions<CatalogueOptions>>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<CatalogueSource>>()));
        services.AddSingleton(sp => new CatalogueOverrides(
            hasDatabase ? sp.GetRequiredService<CatalogueOverrideStore>() : null,
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<IOptions<CatalogueOptions>>(),
            sp.GetRequiredService<ILogger<CatalogueOverrides>>()));
        services.AddSingleton<ICatalogueOverrides>(sp => sp.GetRequiredService<CatalogueOverrides>());
        services.AddSingleton<ITenantCatalogueNotes>(sp => sp.GetRequiredService<CatalogueOverrides>());
        services.AddSingleton<ICatalogueOverrideAdmin, CatalogueOverrideAdmin>();
        // The approved example store (FR-CAT-011) and the review queue with its promotions (FR-ADM-007).
        var dataRoot = configuration[DataFolder.Setting] ?? DataFolder.Default;
        services.AddSingleton<ExampleRepository>();
        services.AddSingleton(sp => new ExampleChecker(sp.GetRequiredService<TenantQueryRunner>(), dataRoot));
        services.AddSingleton(sp =>
        {
            var source = sp.GetRequiredService<CatalogueSource>();
            return new ExampleStore(
                hasDatabase ? sp.GetRequiredService<ExampleRepository>() : null,
                () => source.Current.Content.StopWords,
                sp.GetRequiredService<IOptions<CatalogueOptions>>());
        });
        services.AddSingleton<IExampleStore>(sp => sp.GetRequiredService<ExampleStore>());
        services.AddSingleton<ExampleAdmin>();
        services.AddSingleton<IExampleAdmin>(sp => sp.GetRequiredService<ExampleAdmin>());
        services.AddSingleton<IFeedbackReview, FeedbackReview>();
        services.AddSingleton<DraftStore>();
        services.AddSingleton<ICatalogueDraftAdmin, CatalogueDraftAdmin>();
        services.AddSingleton<IDynamicReportHarvester>(sp => new DynamicReportHarvester(
            sp.GetRequiredService<TenantQueryRunner>(),
            sp.GetRequiredService<DraftStore>(),
            sp.GetRequiredService<CatalogueSource>(),
            sp.GetRequiredService<IAuditLog>(),
            sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<ICatalogueAdmin>(sp => new CatalogueAdmin(
            sp.GetRequiredService<CatalogueVersionStore>(),
            sp.GetRequiredService<CatalogueSource>(),
            sp.GetService<CatalogueValidator>() ?? new CatalogueValidator(sp.GetRequiredService<TenantQueryRunner>(), sp.GetRequiredService<IAuditLog>()),
            sp.GetRequiredService<IAuditLog>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<IOptions<CatalogueOptions>>(),
            sp.GetRequiredService<ExampleAdmin>()));
    }

    private static IServiceCollection AddPlaceAliases(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<IValidateOptions<PlaceAliasOptions>, PlaceAliasOptionsValidator>();
        services.AddOptions<PlaceAliasOptions>().Bind(configuration.GetSection(PlaceAliasOptions.Section)).ValidateOnStart();
        services.AddAgentDbConnections(configuration);
        services.AddSingleton<PlaceAliasStore>();
        services.AddSingleton<IPlaceAliasResolver, PlaceAliasResolver>();
        services.AddSingleton<IPlaceAliasAdmin, PlaceAliasAdmin>();
        return services;
    }
}
