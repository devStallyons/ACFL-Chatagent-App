using Colorfly.Agent.Core.Voice;
using Colorfly.Agent.Infrastructure.Runs;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Colorfly.Agent.Infrastructure.Voice;

/// <summary>Registers voice input (E12).</summary>
public static class VoiceExtensions
{
    /// <summary>The upload service, the adapters and the purge, for the service.</summary>
    /// <param name="services">The services.</param>
    /// <param name="configuration">Settings of E12 §7.</param>
    /// <param name="environmentName">Name of the host environment: <c>fake</c> and <c>openaicompatible</c> depend on it.</param>
    public static IServiceCollection AddVoice(this IServiceCollection services, IConfiguration configuration, string environmentName)
    {
        services.AddVoiceProviders(configuration, environmentName);
        services.AddSingleton<VoiceService>();
        services.AddSingleton<IVoiceTranscriber>(sp => sp.GetRequiredService<VoiceService>());
        services.AddHostedService<VoicePurge>();
        return services;
    }

    /// <summary>Only the adapters, for the bake-off of the admin CLI.</summary>
    public static IServiceCollection AddVoiceProviders(this IServiceCollection services, IConfiguration configuration, string? environmentName)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        services.TryAddSingleton(VoiceEnvironment.Of(environmentName));
        services.TryAddSingleton<IValidateOptions<VoiceOptions>, VoiceOptionsValidator>();
        services.AddOptions<VoiceOptions>().Bind(configuration.GetSection(VoiceOptions.Section)).ValidateOnStart();

        var connection = configuration.GetConnectionString("AgentDb");
        services.AddAgentDbConnections(configuration);
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton(sp => new VoiceClock(sp.GetRequiredService<TimeProvider>()));
        services.TryAddSingleton<VoiceStore>();
        services.TryAddSingleton<VoiceTelemetry>();
        services.TryAddSingleton(_ => new VoiceTransport(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) }));
        services.AddSingleton<ISpeechToText, FakeSpeechToText>();
        services.AddSingleton<ISpeechToText, SarvamSpeechToText>();
        services.AddSingleton<ISpeechToText, AzureSpeechToText>();
        services.AddSingleton<ISpeechToText, OpenAiCompatibleSpeechToText>();
        services.TryAddSingleton<SpeechProviders>();
        return services;
    }
}
