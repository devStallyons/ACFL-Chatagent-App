using Colorfly.Agent.Api.Hosting;
using Colorfly.Agent.Core.Audit;
using Colorfly.Agent.Core.Conversations;
using Colorfly.Agent.Core.Runs;
using Colorfly.Agent.Infrastructure.Runs;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using OpenTelemetry.Trace;

namespace Colorfly.Agent.Api.Chat;

/// <summary>The <c>/v1</c> chat API (E03). It needs the tenant registry and the audit log of E02, the memory of E04 and the cost control of E13.</summary>
public static class ChatApiExtensions
{
    private const string Prefix = "/v1";

    /// <summary>Call it after the other services: see <see cref="ContractDocument.IsBeingGenerated"/>.</summary>
    public static WebApplicationBuilder AddChatApi(this WebApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var services = builder.Services;
        services.AddSingleton<IValidateOptions<ChatApiOptions>, ChatApiOptionsValidator>();
        services.AddOptions<ChatApiOptions>().BindConfiguration(ChatApiOptions.Section).ValidateOnStart();

        services.AddCors();
        services.AddSingleton<InstanceName>();
        services.AddSingleton<ChatTelemetry>();
        services.ConfigureOpenTelemetryTracerProvider(traces => traces.AddSource(ChatTelemetry.SourceName));

        services.AddSingleton<ClientAddress>();
        services.AddSingleton<LoginGuard>();
        services.AddSingleton<RateLimits>();
        services.AddSingleton<RequestPipeline>();
        services.AddSingleton<SecurityEvents>();
        services.AddHostedService(sp => sp.GetRequiredService<SecurityEvents>());
        services.AddSingleton<IForeignReferenceLog>(sp => sp.GetRequiredService<SecurityEvents>());

        services.AddAgentDbConnections(builder.Configuration);
        services.AddSingleton<IRunStore>(sp => new SqlRunStore(sp.GetRequiredService<IAgentDbConnectionFactory>(), sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<RunRegistry>();
        services.AddSingleton<PageCursors>();
        services.AddSingleton<RunRecorder>();
        services.AddSingleton<RunExecutor>();
        services.AddSingleton<RunStatsSetting>();
        services.AddHostedService(sp => sp.GetRequiredService<RunStatsSetting>());
        services.AddHostedService<CancelPoller>();
        services.AddHostedService<RunMaintenance>();
        services.AddHostedService<UsageMaintenance>();

        // There is no agent core without an API key (AddAgentCore). Everywhere else such a run ends with LLM_UNAVAILABLE.
        if (builder.Environment.IsDevelopment())
        {
            var pause = TimeSpan.FromMilliseconds(builder.Configuration.GetValue(PlaceholderAgentRunner.PauseSetting, 300));
            services.TryAddSingleton<IAgentRunner>(sp => new PlaceholderAgentRunner(sp.GetRequiredService<TimeProvider>(), pause));
        }

        services.AddContractDocument();
        if (ContractDocument.IsBeingGenerated)
        {
            services.RemoveAll<IHostedService>(); // a build must not migrate a database or write to one
        }

        return builder;
    }

    public static void MapChatApi(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        var origins = app.Services.GetRequiredService<IOptions<ChatApiOptions>>().Value.Cors.AllowedOrigins;
        app.UseWhen(http => http.Request.Path.StartsWithSegments(Prefix), branch =>
        {
            branch.UseMiddleware<RequestPipeline>();
            if (origins.Count > 0) // E03 §5.10: exact origins, no credentials; a preflight ends here with 204
            {
                branch.UseCors(policy => policy
                    .WithOrigins([.. origins])
                    .WithMethods(ApiCorsOptions.Methods)
                    .WithHeaders(ApiCorsOptions.AllowedHeaders)
                    .WithExposedHeaders(ApiCorsOptions.ExposedHeaders)
                    .DisallowCredentials());
            }
        });

        // Every endpoint of the group is authenticated. The one group for later /v1 endpoints as well.
        var api = app.MapListeners(AgentListeners.Public).MapGroup(Prefix).AddEndpointFilter<RouteGroupBuilder, AuthenticationFilter>();
        api.MapRuns();
        api.MapFeedback();
        api.MapFiles();
        api.MapConfirmations();
        api.MapThreads();
        api.MapResults();
        api.MapSchedules();
        api.MapVoice();
        app.MapDeliveryLinks();
    }
}
