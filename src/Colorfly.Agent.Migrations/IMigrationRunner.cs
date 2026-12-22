namespace Colorfly.Agent.Migrations;

/// <summary>Applies the agent DB scripts, the Hangfire schema and the grants (UC-OPS-05).</summary>
public interface IMigrationRunner
{
    /// <summary>
    /// Runs pending scripts, installs or upgrades Hangfire, re-applies grants. Waits while another migrate of the
    /// same database runs, so several processes may call it at the same time.
    /// </summary>
    /// <exception cref="MigrationFailedException">Any step failed; nothing after it ran.</exception>
    Task<MigrationReport> MigrateAsync(string connectionString, bool createIfMissing, CancellationToken ct);

    /// <summary>Every embedded agent script in run order, with the UTC time it was applied (null while pending).</summary>
    Task<IReadOnlyList<ScriptStatus>> StatusAsync(string connectionString, CancellationToken ct);
}
