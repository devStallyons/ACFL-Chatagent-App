using System.Text.Json.Serialization;

namespace Colorfly.Agent.Core.Runs.Events;

/// <summary>
/// <c>colorfly.confirmation</c>: a card the user approves or rejects with <c>POST /v1/confirmations/{id}</c> (E03 §5.5.6,
/// E10 §5.1, E11 §3.1). Nothing is sent or scheduled before that.
/// </summary>
/// <param name="ConfirmationId"><c>cf_</c> and 26 characters.</param>
/// <param name="Kind"><c>delivery</c>, <c>schedule</c> or <c>stopSchedule</c>.</param>
/// <param name="Summary">One line for the title of the card, at most 200 characters.</param>
/// <param name="Details">What the card shows.</param>
/// <param name="ExpiresAt">When the card can no longer be approved, UTC.</param>
public sealed record ConfirmationPart(string ConfirmationId, string Kind, string Summary, ConfirmationDetails Details, DateTimeOffset ExpiresAt) : RunPart
{
    public override string EventName => "colorfly.confirmation";

    [JsonConverter(typeof(UtcSecondsConverter))]
    public DateTimeOffset ExpiresAt { get; init; } = ExpiresAt;
}

/// <param name="Channel"><c>email</c> or <c>whatsapp</c>.</param>
/// <param name="RecipientMasked">Never the whole address (BR-DLV-E10-08).</param>
/// <param name="Format">Format of the file.</param>
/// <param name="FileName">Name of the file; a schedule has none yet.</param>
/// <param name="SizeBytes">Size of the file; a schedule has none yet.</param>
/// <param name="Mode"><c>attachment</c>, <c>link</c>, <c>document</c> or <c>template_link</c>; a schedule has none yet.</param>
/// <param name="Unverified">The figures come from generated SQL (Tier 3).</param>
public sealed record ConfirmationDetails(
    string Channel,
    string RecipientMasked,
    FileFormat Format,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? FileName,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? SizeBytes,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Mode,
    bool Unverified)
{
    /// <summary>For the kinds <c>schedule</c> and <c>stopSchedule</c> (E11): what will run when.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ScheduleCard? Schedule { get; init; }

    /// <summary>The schedule of the card; the first one of a card that stops several.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? ScheduleId { get; init; }

    /// <summary>For <c>stopSchedule</c>: every schedule the card stops (1-10).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<Guid>? ScheduleIds { get; init; }
}

/// <summary><c>details.schedule</c> of E03 §5.5.6.</summary>
/// <param name="ReportTitle">Title of the report.</param>
/// <param name="Interpretation">What it calculates, and for which period.</param>
/// <param name="Rrule">The rule, for example <c>FREQ=WEEKLY;BYDAY=MO;BYHOUR=9;BYMINUTE=0</c>.</param>
/// <param name="Tz"><c>Asia/Kolkata</c>.</param>
/// <param name="HumanText">The recurrence in words, with the time in IST.</param>
/// <param name="NextRunAt">The first run, UTC.</param>
/// <param name="NextRuns">Up to 3 runs, UTC.</param>
public sealed record ScheduleCard(
    string ReportTitle, string? Interpretation, string Rrule, string Tz, string HumanText,
    [property: JsonConverter(typeof(UtcSecondsConverter))] DateTimeOffset NextRunAt, IReadOnlyList<string> NextRuns)
{
    /// <summary>For example "Skips months without day 31" or "Fixed period" (BR-SCH-E11-04, -08). Empty for none.</summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];
}
