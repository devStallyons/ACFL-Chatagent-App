namespace Colorfly.Agent.Core.Catalogues;

/// <summary>
/// One loaded version of the catalogue, as the agent core sees it. The catalogue layer gives the real type; a run keeps the
/// one it started with until it ends (BR-CAT-E06-13).
/// </summary>
public interface ICatalogueSnapshot
{
    /// <summary>The version that runs, audit rows and <c>/version</c> record.</summary>
    string Version { get; }

    /// <summary>Segment S3 of the prompt: the entries that every role may use.</summary>
    string IndexText { get; }
}

/// <summary>The published catalogue version this process uses now, for <c>/version</c> (TC-CAT-041).</summary>
public interface IPublishedCatalogueVersion
{
    /// <summary>Null while the process works from the files of the image.</summary>
    string? Version { get; }
}

/// <summary>What the run context says about the catalogue of one tenant (E06 §3.5): never part of the cached prefix.</summary>
public interface ITenantCatalogueNotes
{
    /// <summary>Ids of the entries that the tenant has switched off, sorted; empty when there are none.</summary>
    Task<IReadOnlyList<string>> DisabledEntriesAsync(Guid tenantId, CancellationToken ct);
}
