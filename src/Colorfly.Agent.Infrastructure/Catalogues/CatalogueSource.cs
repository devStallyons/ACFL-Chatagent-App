using System.Collections.Concurrent;
using Colorfly.Agent.Catalogue;
using Colorfly.Agent.Catalogue.Bundles;
using Colorfly.Agent.Catalogue.Loading;
using Colorfly.Agent.Core.Catalogues;
using Colorfly.Agent.Core.Runs;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Colorfly.Agent.Infrastructure.Catalogues;

/// <summary>
/// The catalogue of this process (FR-CAT-007): the Active version of the agent database once one is published, otherwise the
/// files of the image as before (E06 §3.4 PoC). A new version replaces the old one in one step; runs that have started keep
/// the snapshot they pinned (<see cref="CatalogueAccess.For"/>), and the old one is gone when its last run ends.
/// </summary>
/// <param name="files">The files of the image: the fallback, and all there is without an agent database.</param>
/// <param name="store">The versions; null without an agent database.</param>
/// <param name="acceptPlaceholders">As for the files: views that no DBA has reviewed are accepted in development only.</param>
internal sealed partial class CatalogueSource(
    CatalogueFiles files, CatalogueVersionStore? store, bool acceptPlaceholders, IOptions<CatalogueOptions> options, TimeProvider time, ILogger<CatalogueSource> logger)
    : ICatalogue, IPublishedCatalogueVersion, IDisposable
{
    private readonly SemaphoreSlim refreshing = new(1, 1);
    private readonly ConcurrentDictionary<string, CatalogueSnapshot> byVersion = new(StringComparer.Ordinal);
    private volatile Loaded? published;

    public CatalogueSnapshot Current => published?.Snapshot ?? files.Current;

    /// <inheritdoc/>
    public string? Version => published?.Snapshot.Version;

    /// <summary>The files of the image, for a check of a folder.</summary>
    public CatalogueFiles Files => files;

    /// <summary>When this process loaded the Active version; null while it works from the files.</summary>
    public DateTimeOffset? LoadedAt => published?.At;

    /// <summary>Whether views that no DBA has reviewed are accepted.</summary>
    public bool AcceptPlaceholders => acceptPlaceholders;

    /// <inheritdoc/>
    public void Dispose() => refreshing.Dispose();

    /// <summary>
    /// Reads which version is Active and loads it when it is another one than this process has. Without one the files are
    /// used again.
    /// </summary>
    /// <exception cref="RunStoreException">The agent database cannot be used; the catalogue stays as it was.</exception>
    public async Task<CatalogueSnapshot> RefreshAsync(CancellationToken ct)
    {
        if (store is null)
        {
            return Current;
        }

        await refreshing.WaitAsync(ct);
        try
        {
            var active = await store.ReadActiveAsync(ct);
            if (active is null)
            {
                if (published is not null)
                {
                    LogBackToFiles();
                }

                published = null;
                return files.Current;
            }

            if (published?.Snapshot.Version != active.Version)
            {
                var snapshot = await LoadAsync(active.Version, ct)
                    ?? throw new RunStoreException($"The active catalogue version {active.Version} has gone.");
                published = new(snapshot, time.GetUtcNow());
                LogActivated(snapshot.Version);
            }

            return published.Snapshot;
        }
        finally
        {
            refreshing.Release();
        }
    }

    /// <summary>A stored version as a snapshot; null when it is not stored.</summary>
    /// <exception cref="InvalidOperationException">The stored bundle cannot be loaded, which its check before storing excludes.</exception>
    public async Task<CatalogueSnapshot?> LoadAsync(string version, CancellationToken ct)
    {
        if (byVersion.TryGetValue(version, out var known))
        {
            return known;
        }

        if (await FolderOfAsync(version, ct) is not { } folder)
        {
            return null;
        }

        var result = CatalogueValidator.Load(folder, acceptPlaceholders, version);
        var snapshot = result.Snapshot ?? throw new InvalidOperationException(
            $"The catalogue version {version} cannot be loaded: " + string.Join("; ", result.Findings.Where(finding => finding.Level == FindingLevel.Error).Take(5)));

        // Only the versions in use stay in memory: a run that still holds an older one keeps it alive itself.
        foreach (var old in byVersion.Keys.Where(key => key != version && key != published?.Snapshot.Version))
        {
            byVersion.TryRemove(old, out _);
        }

        return byVersion.GetOrAdd(version, snapshot);
    }

    /// <summary>The folder with the unpacked bundle of a stored version; null when it is not stored.</summary>
    public async Task<string?> FolderOfAsync(string version, CancellationToken ct)
    {
        var folder = Path.Combine(options.Value.BundleFolder, version.Replace('+', '_'));
        if (File.Exists(Path.Combine(folder, CatalogueReader.HeaderFile)))
        {
            return folder; // a bundle never changes, so an unpacked one is the same
        }

        if (store is null || await store.ReadBundleAsync(version, ct) is not { } bytes)
        {
            return null;
        }

        Unpack(CatalogueBundle.Open(bytes), folder);
        return folder;
    }

    /// <summary>Unpacks into a folder of its own first, so that no process ever sees half a bundle.</summary>
    public static void Unpack(OpenedBundle bundle, string folder)
    {
        var temporary = folder + "." + Guid.NewGuid().ToString("N")[..8];
        bundle.ExtractTo(temporary);
        try
        {
            Directory.Move(temporary, folder);
        }
        catch (IOException) when (Directory.Exists(folder))
        {
            Directory.Delete(temporary, recursive: true); // another process was faster
        }
    }

    private sealed record Loaded(CatalogueSnapshot Snapshot, DateTimeOffset At);

    [LoggerMessage(EventId = 6213, EventName = "catalogue.activated", Level = LogLevel.Information, Message = "Catalogue {CatalogueVersion} is in use now")]
    private partial void LogActivated(string catalogueVersion);

    [LoggerMessage(EventId = 6214, EventName = "catalogue.files", Level = LogLevel.Warning, Message = "No catalogue version is active: the files of the image are in use again")]
    private partial void LogBackToFiles();
}
