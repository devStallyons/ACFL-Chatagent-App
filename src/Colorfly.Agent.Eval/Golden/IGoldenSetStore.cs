using Colorfly.Agent.Core.Tenancy;

namespace Colorfly.Agent.Eval.Golden;

/// <summary>The imported golden sets in the agent database (E14 §5.3). The folder is checked by <see cref="GoldenSetValidator"/>.</summary>
public interface IGoldenSetStore
{
    /// <summary>Stores a version. Nothing is written when the same files were imported before.</summary>
    /// <param name="goldenSet">A set without mistakes.</param>
    /// <param name="actor">Who imports it.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>False when the version was there already.</returns>
    /// <exception cref="TenantAdminException">The version exists with other content, or the database cannot be used.</exception>
    Task<bool> ImportAsync(GoldenSet goldenSet, Actor actor, CancellationToken ct);

    /// <summary>Null when the version was not imported.</summary>
    /// <exception cref="Core.Runs.RunStoreException">The agent database cannot be used.</exception>
    Task<GoldenSet?> GetAsync(string setVersion, CancellationToken ct);
}
