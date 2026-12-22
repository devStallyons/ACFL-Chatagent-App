using Colorfly.Agent.Catalogue.Loading;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Colorfly.Agent.Infrastructure.Catalogues;

/// <summary>Reads the catalogue when the process starts: a wrong one stops the start, not the first question (FR-CAT-004).</summary>
/// <param name="isOn">False without an API key: then no question can be answered, and a missing catalogue is no error.</param>
internal sealed partial class CatalogueStartup(bool isOn, CatalogueFiles files, ILogger<CatalogueStartup> logger) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (!files.Exists && !isOn)
        {
            LogMissing();
            return Task.CompletedTask;
        }

        var snapshot = files.Current;
        foreach (var finding in files.Findings.Where(finding => finding.Level == FindingLevel.Warning))
        {
            LogWarning(finding.Entry, finding.Path, finding.Message);
        }

        LogLoaded(snapshot.Version);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    [LoggerMessage(EventId = 6210, EventName = "catalogue.loaded", Level = LogLevel.Information, Message = "Catalogue {CatalogueVersion} is in use")]
    private partial void LogLoaded(string catalogueVersion);

    [LoggerMessage(EventId = 6211, EventName = "catalogue.warning", Level = LogLevel.Debug, Message = "Catalogue entry {Entry} {Path}: {Problem}")]
    private partial void LogWarning(string entry, string path, string problem);

    [LoggerMessage(EventId = 6212, EventName = "catalogue.missing", Level = LogLevel.Warning, Message = "There is no catalogue: the agent could not answer questions about data")]
    private partial void LogMissing();
}
