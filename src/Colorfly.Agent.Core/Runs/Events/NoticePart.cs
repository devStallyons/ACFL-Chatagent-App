using System.Text.Json.Serialization;

namespace Colorfly.Agent.Core.Runs.Events;

/// <summary><c>colorfly.notice</c>: a remark about the answer (E03 §5.5.7).</summary>
/// <param name="Level">How important it is.</param>
/// <param name="Code">What it is about.</param>
/// <param name="Text">Plain language, at most 300 characters.</param>
public sealed record NoticePart(NoticeLevel Level, NoticeCode Code, string Text) : RunPart
{
    public override string EventName => "colorfly.notice";
}

[JsonConverter(typeof(JsonStringEnumConverter<NoticeLevel>))]
public enum NoticeLevel
{
    [JsonStringEnumMemberName("info")]
    Info,

    [JsonStringEnumMemberName("warning")]
    Warning,
}

/// <summary>Closed list; a new code is a minor version of the contract (FR-API-019).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<NoticeCode>))]
public enum NoticeCode
{
    [JsonStringEnumMemberName("TRUNCATED")]
    Truncated,

    [JsonStringEnumMemberName("INLINE_LIMIT")]
    InlineLimit,

    [JsonStringEnumMemberName("TIER3_UNVERIFIED")]
    Tier3Unverified,

    [JsonStringEnumMemberName("NUMBER_CHECK_FALLBACK")]
    NumberCheckFallback,

    [JsonStringEnumMemberName("EMPTY_RESULT")]
    EmptyResult,

    [JsonStringEnumMemberName("CHART_SKIPPED")]
    ChartSkipped,

    [JsonStringEnumMemberName("VALUES_AS_TEXT")]
    ValuesAsText,

    [JsonStringEnumMemberName("BUDGET_WARNING")]
    BudgetWarning,

    [JsonStringEnumMemberName("EXPORT_QUEUED")]
    ExportQueued,

    [JsonStringEnumMemberName("RESULT_EXPIRED")]
    ResultExpired,

    [JsonStringEnumMemberName("SCHEDULE_SKIPPED")]
    ScheduleSkipped,

    [JsonStringEnumMemberName("SCHEDULE_FAILED")]
    ScheduleFailed,

    [JsonStringEnumMemberName("SCHEDULE_NO_DATA")]
    ScheduleNoData,

    /// <summary>A file was sent by email or WhatsApp (E10). Added in contract 1.3.</summary>
    [JsonStringEnumMemberName("DELIVERY_SENT")]
    DeliverySent,

    /// <summary>A file could not be sent (E10). Added in contract 1.3.</summary>
    [JsonStringEnumMemberName("DELIVERY_FAILED")]
    DeliveryFailed,
}
