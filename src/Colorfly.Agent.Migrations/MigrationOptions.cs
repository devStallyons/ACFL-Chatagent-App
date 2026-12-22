using System.Reflection;

namespace Colorfly.Agent.Migrations;

/// <summary>Where the scripts come from and how they run (E01 §7.4).</summary>
/// <param name="ScriptAssembly">Assembly holding the scripts as embedded resources.</param>
/// <param name="AgentScriptPrefix">Resource-name prefix of the journaled, run-once scripts.</param>
/// <param name="GrantScriptPrefix">Resource-name prefix of the grant scripts, re-run on every migrate.</param>
/// <param name="CommandTimeout">Per-script command timeout.</param>
/// <param name="InstallHangfireSchema">Install or upgrade the <c>hangfire</c> schema after the scripts.</param>
public sealed record MigrationOptions(
    Assembly ScriptAssembly,
    string AgentScriptPrefix,
    string GrantScriptPrefix,
    TimeSpan CommandTimeout,
    bool InstallHangfireSchema)
{
    /// <summary>How long a migrate waits for another one to finish before it fails.</summary>
    public TimeSpan LockTimeout { get; init; } = TimeSpan.FromSeconds(120);

    public static MigrationOptions Default { get; } = new(
        typeof(MigrationOptions).Assembly,
        "Colorfly.Agent.Migrations.Scripts.Agent.",
        "Colorfly.Agent.Migrations.Scripts.Grants.",
        TimeSpan.FromSeconds(600),
        InstallHangfireSchema: true);
}
