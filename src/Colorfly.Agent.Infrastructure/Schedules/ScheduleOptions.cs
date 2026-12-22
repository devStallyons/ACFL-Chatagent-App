using System.Globalization;
using Microsoft.Extensions.Options;

namespace Colorfly.Agent.Infrastructure.Schedules;

/// <summary>Section <c>Colorfly:Schedules</c> (E11 §7).</summary>
public sealed class ScheduleOptions
{
    public const string Section = "Colorfly:Schedules";

    /// <summary>Off, the schedule tools are not offered and nothing is dispatched.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Non-terminal schedules (Draft, Active, Paused) per user, 1-50 [DR-0080].</summary>
    public int MaxActivePerUser { get; set; } = 10;

    /// <summary>Non-terminal schedules per tenant, 1-1,000 [DR-0080].</summary>
    public int MaxActivePerTenant { get; set; } = 100;

    /// <summary>How late an occurrence may still run, 0-24 h [DR-0080].</summary>
    public TimeSpan MisfireWindow { get; set; } = TimeSpan.FromHours(6);

    /// <summary>Waits before the retries of a transient failure, <c>hh:mm</c> or <c>hh:mm:ss</c> separated by commas, 0-3 entries of at most 2 h.</summary>
    public string RetryDelays { get; set; } = "00:05,00:15,00:45";

    /// <summary>Consecutive Failed, Skipped or Missed occurrences that fail the schedule, 1-10 [DR-0137].</summary>
    public int AutoFailAfterConsecutive { get; set; } = 3;

    /// <summary>Due schedules per tick of the dispatcher, 1-500.</summary>
    public int DispatcherBatchSize { get; set; } = 50;

    /// <summary>Minutes of the hour a schedule may start at, a subset of 0-59.</summary>
    public string AllowedMinutes { get; set; } = "0,15,30,45";

    /// <summary>The time "evening" stands for, in India [ASSUMPTION of E11].</summary>
    public string DefaultEveningTime { get; set; } = "18:00";

    /// <summary>
    /// The pause and resume of E11 §3.5 (job <c>schedule-pause-sync</c> and the events). Off, a disabled tenant, a blocked
    /// user or a paused template pauses nothing, and each occurrence is skipped by the checks of its run (TC-SCH-039).
    /// </summary>
    public bool PauseSync { get; set; } = true;

    public QueueOptions Queue { get; set; } = new();

    public IReadOnlyList<TimeSpan> Delays => ParseDelays(RetryDelays) ?? [];

    public IReadOnlyList<int> Minutes => ParseMinutes(AllowedMinutes) ?? [];

    public TimeOnly Evening => TimeOnly.TryParseExact(DefaultEveningTime, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time) ? time : new(18, 0);

    private static readonly string[] DelayFormats = [@"hh\:mm", @"hh\:mm\:ss"];

    /// <summary>
    /// A time span in configuration as <c>hours:minutes[:seconds]</c> with hours up to 24: the binder reads "24:00:00" as
    /// 24 days, E11 §7 means 24 hours. Null for every other text, which the binder reads as usual.
    /// </summary>
    internal static TimeSpan? HoursOf(string? text)
    {
        var parts = (text ?? "").Trim().Split(':');
        return parts.Length is 2 or 3 && parts.All(part => part.Length is 1 or 2 && part.All(char.IsAsciiDigit))
            && int.Parse(parts[0], CultureInfo.InvariantCulture) == 24
            ? new TimeSpan(24, int.Parse(parts[1], CultureInfo.InvariantCulture), parts.Length == 3 ? int.Parse(parts[2], CultureInfo.InvariantCulture) : 0)
            : null;
    }

    internal static IReadOnlyList<TimeSpan>? ParseDelays(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return [];
        }

        var delays = new List<TimeSpan>();
        foreach (var part in text.Split(',', StringSplitOptions.TrimEntries))
        {
            if (!TimeSpan.TryParseExact(part, DelayFormats, CultureInfo.InvariantCulture, out var delay))
            {
                return null;
            }

            delays.Add(delay);
        }

        return delays;
    }

    internal static IReadOnlyList<int>? ParseMinutes(string? text)
    {
        var minutes = new List<int>();
        foreach (var part in (text ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (!int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var minute) || minute > 59)
            {
                return null;
            }

            minutes.Add(minute);
        }

        return minutes.Count == 0 ? null : minutes;
    }

    public sealed class QueueOptions
    {
        /// <summary>Workers of the Hangfire queue <c>schedules</c>, 1-20.</summary>
        public int Workers { get; set; } = 4;

        /// <summary>False: this instance runs no occurrences; another one does.</summary>
        public bool RunServer { get; set; } = true;

        /// <summary>False: this instance does not look for due occurrences every minute; another one does.</summary>
        public bool RunDispatcher { get; set; } = true;
    }
}

/// <summary>The ranges of E11 §7; a wrong value stops the start.</summary>
internal sealed class ScheduleOptionsValidator : IValidateOptions<ScheduleOptions>
{
    public ValidateOptionsResult Validate(string? name, ScheduleOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var problems = new List<string>();
        Check(options.MaxActivePerUser is >= 1 and <= 50, "MaxActivePerUser must be 1-50.");
        Check(options.MaxActivePerTenant is >= 1 and <= 1_000, "MaxActivePerTenant must be 1-1000.");
        Check(options.MisfireWindow >= TimeSpan.Zero && options.MisfireWindow <= TimeSpan.FromHours(24), "MisfireWindow must be 00:00:00-24:00:00.");
        var delays = ScheduleOptions.ParseDelays(options.RetryDelays);
        Check(delays is { Count: <= 3 } && delays.All(delay => delay > TimeSpan.Zero && delay <= TimeSpan.FromHours(2)), "RetryDelays must be 0-3 times hh:mm of at most 02:00.");
        Check(options.AutoFailAfterConsecutive is >= 1 and <= 10, "AutoFailAfterConsecutive must be 1-10.");
        Check(options.DispatcherBatchSize is >= 1 and <= 500, "DispatcherBatchSize must be 1-500.");
        Check(ScheduleOptions.ParseMinutes(options.AllowedMinutes) is not null, "AllowedMinutes must be minutes 0-59 separated by commas.");
        Check(TimeOnly.TryParseExact(options.DefaultEveningTime, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out _), "DefaultEveningTime must be HH:mm.");
        Check(options.Queue.Workers is >= 1 and <= 20, "Queue:Workers must be 1-20.");
        return problems.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(problems.Select(problem => $"{ScheduleOptions.Section}: {problem}"));

        void Check(bool ok, string problem)
        {
            if (!ok)
            {
                problems.Add(problem);
            }
        }
    }
}
