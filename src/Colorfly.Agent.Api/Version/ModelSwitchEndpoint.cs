using Colorfly.Agent.Api.Hosting;
using Colorfly.Agent.Core.Llm;

namespace Colorfly.Agent.Api.Version;

/// <summary>
/// <c>POST /development/model</c> on the admin listener, in Development only: the test client switches the model without
/// a restart (<see cref="ModelSwitch"/>). Runs that started before keep their model. Not mapped elsewhere (DR-0065).
/// </summary>
public static partial class ModelSwitchEndpoint
{
    public const string Path = "/development/model";

    public static void MapModelSwitch(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        if (!app.Environment.IsDevelopment())
        {
            return;
        }

        app.MapListeners(AgentListeners.Admin).MapPost(Path, (SwitchBody body, ModelSwitch models, ILoggerFactory logs) =>
        {
            var before = models.Current;
            if (!models.TrySwitch(body.Model))
            {
                return Results.BadRequest(new { error = "unknown_model", choices = models.Choices });
            }

            LogSwitched(logs.CreateLogger(typeof(ModelSwitchEndpoint)), before, models.Current);
            return Results.Ok(new { model = models.Current });
        });
    }

    [LoggerMessage(EventId = 5015, EventName = "agent.model_switched", Level = LogLevel.Warning, Message = "The model of new runs is switched from {before} to {after}")]
    private static partial void LogSwitched(ILogger logger, string before, string after);

    private sealed record SwitchBody(string? Model);
}
