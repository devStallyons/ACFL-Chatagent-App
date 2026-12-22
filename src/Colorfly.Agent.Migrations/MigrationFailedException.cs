namespace Colorfly.Agent.Migrations;

/// <summary>
/// A migrate step failed (exit 7 <c>MIGRATION_FAILED</c>). <see cref="ScriptName"/> is the script file name,
/// or a step in parentheses for failures outside a script: <c>(ensure-database)</c>, <c>(connect)</c>,
/// <c>(lock)</c>, <c>(journal)</c>, <c>(scripts)</c>, <c>(hangfire)</c>, <c>(grants)</c>, <c>(grants:&lt;file&gt;)</c>. The message never contains the connection string.
/// </summary>
public sealed class MigrationFailedException(string scriptName, int sqlErrorNumber, Exception inner)
    : Exception($"{scriptName}: SQL error {sqlErrorNumber}: {inner.Message}", inner)
{
    public string ScriptName { get; } = scriptName;

    /// <summary>SQL Server error number, or 0 when the failure was not a SQL error.</summary>
    public int SqlErrorNumber { get; } = sqlErrorNumber;

    /// <summary>Scripts this run applied before it failed, in order. They stay applied and journaled.</summary>
    public IReadOnlyList<string> AppliedScripts { get; init; } = [];
}
