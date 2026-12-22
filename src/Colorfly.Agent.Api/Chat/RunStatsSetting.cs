using Microsoft.Extensions.Options;

namespace Colorfly.Agent.Api.Chat;

/// <summary>
/// Whether runs end with <c>colorfly.runStats</c> (BR-API-E03-30): as <c>Api:EmitRunStats</c> says, by default in
/// Development and Staging, and never in Production, where a <c>true</c> is turned off with a warning at the start.
/// </summary>
internal sealed partial class RunStatsSetting(IOptions<ChatApiOptions> options, IHostEnvironment environment, ILogger<RunStatsSetting> logger)
    : IHostedService
{
    private readonly bool forcedOff = environment.IsProduction() && options.Value.EmitRunStats == true;

    public bool Emit { get; } = !environment.IsProduction()
        && (options.Value.EmitRunStats ?? (environment.IsDevelopment() || environment.IsStaging()));

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (forcedOff)
        {
            LogForcedOff();
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    [LoggerMessage(EventId = 3070, EventName = "api.run_stats_forced_off", Level = LogLevel.Warning,
        Message = "Api:EmitRunStats is true, but Production never sends colorfly.runStats: it is set to false")]
    private partial void LogForcedOff();
}
