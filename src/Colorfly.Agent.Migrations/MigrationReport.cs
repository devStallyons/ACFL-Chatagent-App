namespace Colorfly.Agent.Migrations;

/// <summary>Outcome of a successful migrate.</summary>
/// <param name="AppliedScripts">Script file names applied by this run, in order.</param>
/// <param name="SkippedCount">Scripts already applied by earlier runs.</param>
/// <param name="HangfireSchema">Schema Hangfire was installed into, or empty when not installed.</param>
/// <param name="HangfireSchemaVersion">Version recorded in <c>[hangfire].[Schema]</c> after the install, or null when not installed.</param>
/// <param name="Duration">Wall-clock time of the run.</param>
public sealed record MigrationReport(
    IReadOnlyList<string> AppliedScripts,
    int SkippedCount,
    string HangfireSchema,
    int? HangfireSchemaVersion,
    TimeSpan Duration);
