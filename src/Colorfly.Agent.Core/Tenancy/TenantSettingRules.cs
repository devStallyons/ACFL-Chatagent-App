using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Colorfly.Agent.Core.Runs;

namespace Colorfly.Agent.Core.Tenancy;

/// <summary>The keys of <c>tenant update --setting key=value</c> and <c>--unset key</c> (E02 §6.2, FR-TEN-014).</summary>
public static class TenantSettingKeys
{
    public const string Tier3Enabled = "tier3.enabled";
    public const string Tier3Roles = "tier3.roles";
    public const string MonthlyBudget = "budget.monthlyUsd";
    public const string TenantRunsPerMinute = "rateLimits.tenantRunsPerMinute";
    public const string TenantConcurrentRuns = "rateLimits.tenantConcurrentRuns";
    public const string UserRunsPerMinute = "rateLimits.userRunsPerMinute";
    public const string UserConcurrentRuns = "rateLimits.userConcurrentRuns";
    public const string MorningTime = "schedule.morningTime";
    public const string DeliveryChannels = "delivery.channels";
    public const string LanguageReply = "language.reply";

    /// <summary>A tenant setting of E08 §7 (FR-ANS-007), not in the table of E02 §6.2.</summary>
    public const string ShowSqlToRoles = "showSqlToRoles";

    /// <summary>In the order of E02 §6.2.</summary>
    public static IReadOnlyList<string> All { get; } =
    [
        Tier3Enabled, Tier3Roles, MonthlyBudget, TenantRunsPerMinute, TenantConcurrentRuns, UserRunsPerMinute, UserConcurrentRuns,
        MorningTime, DeliveryChannels, LanguageReply, ShowSqlToRoles,
    ];
}

/// <summary>A checked setting: <see cref="Value"/> is its JSON as <c>settings_json</c> stores it, or null to remove it.</summary>
/// <param name="Key">One of <see cref="TenantSettingKeys.All"/>.</param>
/// <param name="Value">The value; null for <c>--unset</c>, which gives the default back.</param>
public sealed record TenantSettingChange(string Key, JsonNode? Value);

/// <summary>BR-TEN-E02-06: keys, types and ranges of E02 §6.2. Unknown keys are refused.</summary>
public static partial class TenantSettingRules
{
    /// <summary>Checks every value; nothing may be stored when one is wrong.</summary>
    /// <param name="set">Key and text of each <c>--setting key=value</c>.</param>
    /// <param name="unset">Keys of <c>--unset</c>.</param>
    /// <param name="changes">The checked changes, in the order given.</param>
    /// <returns>The errors, one per wrong key; empty when all may be stored.</returns>
    public static IReadOnlyList<FieldError> Check(
        IReadOnlyList<KeyValuePair<string, string>> set, IReadOnlyList<string> unset, out IReadOnlyList<TenantSettingChange> changes)
    {
        ArgumentNullException.ThrowIfNull(set);
        ArgumentNullException.ThrowIfNull(unset);
        var errors = new List<FieldError>();
        var found = new List<TenantSettingChange>();
        foreach (var (key, text) in set)
        {
            if (!IsKnown(key))
            {
                errors.Add(Unknown(key));
            }
            else if (Parse(key, text ?? "") is var (value, error) && error is not null)
            {
                errors.Add(new($"settings.{key}", error));
            }
            else
            {
                found.Add(new(key, value));
            }
        }

        foreach (var key in unset)
        {
            if (IsKnown(key))
            {
                found.Add(new(key, null));
            }
            else
            {
                errors.Add(Unknown(key));
            }
        }

        if (found.GroupBy(change => change.Key, StringComparer.Ordinal).FirstOrDefault(group => group.Count() > 1) is { } twice)
        {
            errors.Add(new($"settings.{twice.Key}", "is given more than once"));
        }

        changes = errors.Count == 0 ? found : [];
        return errors;
    }

    /// <summary>The effective value of a key, as JSON, for <c>show</c> and for the old and new values of the audit trail.</summary>
    public static JsonNode? ValueOf(TenantSettings settings, string key)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return key switch
        {
            TenantSettingKeys.Tier3Enabled => settings.Tier3.Enabled,
            TenantSettingKeys.Tier3Roles => List(settings.Tier3.Roles),
            TenantSettingKeys.MonthlyBudget => settings.Budget.MonthlyUsd,
            TenantSettingKeys.TenantRunsPerMinute => settings.RateLimits.TenantRunsPerMinute,
            TenantSettingKeys.TenantConcurrentRuns => settings.RateLimits.TenantConcurrentRuns,
            TenantSettingKeys.UserRunsPerMinute => settings.RateLimits.UserRunsPerMinute,
            TenantSettingKeys.UserConcurrentRuns => settings.RateLimits.UserConcurrentRuns,
            TenantSettingKeys.MorningTime => settings.Schedule.MorningTime.ToString("HH:mm", CultureInfo.InvariantCulture),
            TenantSettingKeys.DeliveryChannels => List(settings.Delivery.Channels),
            TenantSettingKeys.LanguageReply => settings.Language.Reply,
            TenantSettingKeys.ShowSqlToRoles => List(settings.ShowSqlToRoles),
            _ => throw new ArgumentException("Not a tenant setting.", nameof(key)),
        };
    }

    /// <summary>Every key with its effective value, defaults included (E02 §5.2 <c>tenant show</c>).</summary>
    public static JsonObject Effective(TenantSettings settings)
    {
        var all = new JsonObject();
        foreach (var key in TenantSettingKeys.All)
        {
            all[key] = ValueOf(settings, key);
        }

        return all;
    }

    private static bool IsKnown(string key) => TenantSettingKeys.All.Contains(key, StringComparer.Ordinal);

    private static FieldError Unknown(string key) =>
        new($"settings.{(KeyText().IsMatch(key) ? key : "(not a key)")}", $"is not a setting; these are: {string.Join(", ", TenantSettingKeys.All)}");

    private static (JsonNode? Value, string? Error) Parse(string key, string text)
    {
        text = text.Trim();
        return key switch
        {
            TenantSettingKeys.Tier3Enabled => text is "true" or "false" ? (text == "true", null) : (null, "must be true or false"),
            TenantSettingKeys.Tier3Roles => Roles(text, tier3: true),
            TenantSettingKeys.ShowSqlToRoles => Roles(text, tier3: false),
            TenantSettingKeys.MonthlyBudget => decimal.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var usd) && usd <= 100_000m
                ? (usd, null)
                : (null, "must be a number from 0 to 100000"),
            TenantSettingKeys.TenantRunsPerMinute => Whole(text, 1, 600),
            TenantSettingKeys.TenantConcurrentRuns => Whole(text, 1, 50),
            TenantSettingKeys.UserRunsPerMinute => Whole(text, 1, 120),
            TenantSettingKeys.UserConcurrentRuns => Whole(text, 1, 10),
            TenantSettingKeys.MorningTime => Time().IsMatch(text) ? (text, null) : (null, "must be a time HH:mm from 00:00 to 23:59 (IST)"),
            TenantSettingKeys.DeliveryChannels => Channels(text),
            TenantSettingKeys.LanguageReply => text is "auto" or "en" ? (text, null) : (null, "must be auto or en"),
            _ => (null, "is not a setting"),
        };
    }

    private static (JsonNode?, string?) Whole(string text, int min, int max) =>
        Digits().IsMatch(text) && int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value >= min && value <= max
            ? (value, null)
            : (null, $"must be a whole number from {min} to {max}");

    /// <summary>Portal roles as the header sends them, case-sensitive; for Tier 3 only those that may have it (BR-ADM-E14-24).</summary>
    private static (JsonNode?, string?) Roles(string text, bool tier3)
    {
        var roles = Items(text);
        if (roles.FirstOrDefault(role => !PortalRoles.IsKnown(role)) is { } unknown)
        {
            return (null, $"{RolePolicyRules.UnknownRole}: {(KeyText().IsMatch(unknown) ? unknown : "(not a role)")} is not one of {string.Join(", ", PortalRoles.All)}");
        }

        if (tier3 && roles.FirstOrDefault(role => !RolePolicy.Tier3Capable.Contains(role, StringComparer.Ordinal)) is { } low)
        {
            return (null, $"{RolePolicyRules.Tier3NotForRole}: {low}; Tier 3 is possible for {string.Join(", ", RolePolicy.Tier3Capable)}");
        }

        return (List(roles), null);
    }

    private static (JsonNode?, string?) Channels(string text)
    {
        var channels = Items(text).Select(channel => channel.ToLowerInvariant()).Distinct(StringComparer.Ordinal).ToList();
        return channels.All(Delivery.Channels.IsKnown) ? (List(channels), null) : (null, "must be email, whatsapp or both");
    }

    private static List<string> Items(string text) =>
        [.. text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.Ordinal)];

    private static JsonArray List(IEnumerable<string> items) => new([.. items.Select(item => (JsonNode)item)]);

    [GeneratedRegex(@"\A([01][0-9]|2[0-3]):[0-5][0-9]\z", RegexOptions.CultureInvariant)]
    private static partial Regex Time();

    [GeneratedRegex(@"\A[0-9]{1,9}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Digits();

    /// <summary>What may be echoed back: text of the admin, but it ends in the audit trail and the terminal.</summary>
    [GeneratedRegex(@"\A[A-Za-z0-9_.\-]{1,64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex KeyText();
}
