using Colorfly.Agent.Core.Runs;

namespace Colorfly.Agent.Core.Catalogues;

/// <summary>
/// Starts the one read of the days of the data of a run (<c>ai.data_freshness</c>, BR-AGT-E05-20) when the run starts, so
/// that it runs while the model works on its first reply: a remote tenant database takes seconds for it. The first data
/// tool then takes the days of that same read.
/// </summary>
public interface IDataDatesPrefetch
{
    /// <summary>Returns at once; a failure shows when the first data tool asks for the days.</summary>
    void Start(RunContext run, CancellationToken ct);
}
