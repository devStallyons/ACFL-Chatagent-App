using Colorfly.Agent.Core.Queries;
using Colorfly.Agent.SqlGuard;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Colorfly.Agent.Infrastructure.Queries;

/// <summary>
/// Reads the data files of the queries when the process starts: a wrong file stops the start, not the first question. It
/// also checks the examples, because the model copies them.
/// </summary>
/// <param name="isOn">False without an API key: then no question can be answered, and the files are not needed.</param>
internal sealed partial class TenantQueryStartup(
    bool isOn, AiViewsFile views, TSqlGuard guard, ITier3ContextBuilder context, ILogger<TenantQueryStartup> logger) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (!isOn)
        {
            return Task.CompletedTask;
        }

        foreach (var example in views.Examples)
        {
            if (guard.Check(example.Sql, GuardProfile.Tier3) is { Accepted: null } result)
            {
                throw new InvalidOperationException(
                    $"The example '{example.Question}' in catalogue/schema/ai-views.yaml is not accepted: "
                    + (result.SyntaxError?.Message ?? string.Join(", ", result.Violations.Select(violation => violation.Rule))));
            }
        }

        context.Build("", []);
        LogReady(views.All.Count, views.Examples.Count, guard.Policy.Version[..12]);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    [LoggerMessage(EventId = 6020, EventName = "sql.ready", Level = LogLevel.Information, Message = "{Views} ai views, {Examples} SQL examples, guard {GuardVersion}")]
    private partial void LogReady(int views, int examples, string guardVersion);
}
