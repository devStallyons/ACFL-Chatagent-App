using System.Globalization;
using System.Text;
using Colorfly.Agent.Core.Schedules;
using Meziantou.Framework.Scheduling;

namespace Colorfly.Agent.Infrastructure.Schedules;

/// <summary>
/// The RRULE subset of E11 (BR-SCH-E11-01 to -05): the server writes the rule from the parts the model gives, and the
/// occurrences are worked out in India time with <c>Meziantou.Framework.Scheduling</c>, then stored in UTC.
/// </summary>
internal static class Recurrence
{
    public const string India = "Asia/Kolkata";

    private static readonly string[] Days = ["MO", "TU", "WE", "TH", "FR", "SA", "SU"];

    /// <summary>Null when the parts can be scheduled, else the tool error.</summary>
    public static string? Validate(RecurrenceArgs args, IReadOnlyCollection<int> allowedMinutes)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(allowedMinutes);
        var freq = args.Freq.ToUpperInvariant();
        if (freq is "HOURLY" or "MINUTELY" or "SECONDLY")
        {
            return ScheduleErrors.FrequencyTooHigh;
        }

        if (freq is not ("DAILY" or "WEEKLY" or "MONTHLY") || args.Interval != 1)
        {
            return ScheduleErrors.RruleUnsupported;
        }

        if (args.Hour is { } hour && hour is < 0 or > 23)
        {
            return ScheduleErrors.RruleUnsupported;
        }

        if (args.Minute is { } minute && !allowedMinutes.Contains(minute))
        {
            return ScheduleErrors.RruleUnsupported;
        }

        if (args.TimeWord is not (null or "morning" or "evening"))
        {
            return ScheduleErrors.RruleUnsupported;
        }

        foreach (var day in args.ByDay)
        {
            var plain = Days.Contains(day, StringComparer.Ordinal);
            var ordinal = freq == "MONTHLY" && day.Length > 2 && Days.Contains(day[^2..], StringComparer.Ordinal) && day[..^2] is "1" or "2" or "3" or "4" or "-1";
            if (!plain && !ordinal)
            {
                return ScheduleErrors.RruleUnsupported;
            }
        }

        if (args.ByMonthDay.Count > 0 && (freq != "MONTHLY" || args.ByDay.Count > 0 || args.ByMonthDay.Any(day => day is < -1 or 0 or > 31)))
        {
            return ScheduleErrors.RruleUnsupported;
        }

        if (freq == "MONTHLY" && args.ByDay.Count == 0 && args.ByMonthDay.Count == 0)
        {
            return ScheduleErrors.RruleUnsupported; // which day of the month?
        }

        return freq == "DAILY" && (args.ByDay.Count > 0 || args.ByMonthDay.Count > 0) ? ScheduleErrors.RruleUnsupported : null;
    }

    /// <summary>The RRULE; "morning" and no time take <paramref name="morning"/>, "evening" <paramref name="evening"/> (BR-SCH-E11-05).</summary>
    public static string ToRrule(RecurrenceArgs args, TimeOnly morning, TimeOnly evening)
    {
        ArgumentNullException.ThrowIfNull(args);
        var time = args.Hour is { } hour ? new TimeOnly(hour, args.Minute ?? 0) : args.TimeWord == "evening" ? evening : morning;
        var rule = new StringBuilder("FREQ=").Append(args.Freq.ToUpperInvariant());
        if (args.ByDay.Count > 0)
        {
            rule.Append(";BYDAY=").AppendJoin(',', args.ByDay);
        }

        if (args.ByMonthDay.Count > 0)
        {
            rule.Append(";BYMONTHDAY=").AppendJoin(',', args.ByMonthDay.Select(day => day.ToString(CultureInfo.InvariantCulture)));
        }

        return rule.Append(CultureInfo.InvariantCulture, $";BYHOUR={time.Hour};BYMINUTE={time.Minute}").ToString();
    }

    /// <summary>The next occurrences strictly after <paramref name="afterUtc"/>, in UTC.</summary>
    public static IReadOnlyList<DateTimeOffset> Next(string rrule, string tz, DateTimeOffset afterUtc, int count)
    {
        var rule = RecurrenceRule.Parse(rrule);
        var zone = TimeZoneInfo.FindSystemTimeZoneById(tz);
        var local = TimeZoneInfo.ConvertTime(afterUtc, zone);

        // The rule has an interval of 1, so the start only sets the time of day: today, at the hour of the rule.
        var start = new DateTime(
            local.Year, local.Month, local.Day, rule.ByHours?.FirstOrDefault() ?? 0, rule.ByMinutes?.FirstOrDefault() ?? 0, 0, DateTimeKind.Unspecified);
        return [.. rule.GetNextOccurrences(start, zone).Where(occurrence => occurrence > afterUtc).Take(count).Select(occurrence => occurrence.ToUniversalTime())];
    }

    /// <summary>All occurrences from <paramref name="fromUtc"/> up to <paramref name="toUtc"/>, both included, at most <paramref name="max"/>.</summary>
    public static IReadOnlyList<DateTimeOffset> Between(string rrule, string tz, DateTimeOffset fromUtc, DateTimeOffset toUtc, int max)
    {
        var found = new List<DateTimeOffset>();
        var after = fromUtc.AddTicks(-1);
        while (found.Count < max && Next(rrule, tz, after, 1) is [var next] && next <= toUtc)
        {
            found.Add(next);
            after = next;
        }

        return found;
    }

    /// <summary>The text of the card, for example "Every week on Monday at 9:00 IST".</summary>
    public static string Describe(string rrule)
    {
        var text = RecurrenceRule.Parse(rrule).GetHumanText(CultureInfo.InvariantCulture) ?? "";
        return string.Concat(text[..1].ToUpperInvariant(), text[1..], " IST");
    }

    /// <summary>The warning of BR-SCH-E11-04 for a day of the month that some months do not have.</summary>
    public static string? WarningOf(string rrule)
    {
        var days = RecurrenceRule.Parse(rrule).ByMonthDays ?? [];
        var last = days.Count == 0 ? 0 : days.Max();
        return last >= 29 ? string.Create(CultureInfo.InvariantCulture, $"Skips months without day {last}") : null;
    }
}
