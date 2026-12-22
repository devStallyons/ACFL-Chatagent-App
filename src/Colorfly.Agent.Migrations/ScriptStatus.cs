namespace Colorfly.Agent.Migrations;

/// <summary>A script file name and when it was applied (UTC); pending while <see cref="AppliedAtUtc"/> is null.</summary>
public sealed record ScriptStatus(string ScriptName, DateTime? AppliedAtUtc)
{
    public bool IsPending => AppliedAtUtc is null;
}
