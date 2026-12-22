namespace Colorfly.Agent.Core.Tenancy;

/// <summary>Effective settings of a tenant (E02 §6.2). Until FR-TEN-014 (MVP) only the budget and the snapshot for evaluations can be changed.</summary>
public sealed record TenantSettings
{
    public static TenantSettings Default { get; } = new();

    public Tier3Settings Tier3 { get; init; } = new(Enabled: true, Roles: ["ADMIN", "SH", "BM", "ZM", "ZSM"]);

    public BudgetSettings Budget { get; init; } = new(MonthlyUsd: 400m);

    public RateLimitSettings RateLimits { get; init; } =
        new(TenantRunsPerMinute: 60, TenantConcurrentRuns: 10, UserRunsPerMinute: 10, UserConcurrentRuns: 2);

    public ScheduleSettings Schedule { get; init; } = new(MorningTime: new TimeOnly(9, 0));

    public DeliverySettings Delivery { get; init; } = new(Channels: ["email"]);

    public LanguageSettings Language { get; init; } = new(Reply: "auto");

    /// <summary>
    /// Portal roles that see the executed SQL of a Tier 3 answer in "how was this calculated?" (<c>showSqlToRoles</c>,
    /// E08 §7, FR-ANS-007). The default is the Tier 3 roles of DR-0233.
    /// </summary>
    public IReadOnlyList<string> ShowSqlToRoles { get; init; } = ["ADMIN", "SH", "BM", "ZM", "ZSM"];

    /// <summary>
    /// The frozen data in the database of the tenant, which golden sets are made for (E14, BR-ADM-E14-03). Null for a
    /// tenant that is not for evaluations.
    /// </summary>
    public string? EvalSnapshotId { get; init; }

    /// <summary>
    /// File formats the tenant allows, out of those of the phase (<c>settings_json.exportFormats</c>, E09 §4.1 step 3 and §10).
    /// Null for all of them.
    /// </summary>
    public IReadOnlyList<string>? ExportFormats { get; init; }

    /// <summary>Voice input for the tenant (<c>settings_json.voiceEnabled</c>, FR-TEN-014, E12 §2); off gives 403 VOICE_DISABLED [DR-0142].</summary>
    public bool VoiceEnabled { get; init; } = true;

    /// <summary>
    /// User codes that may use the role <c>ADMIN</c> in this tenant (<c>settings_json.rolePolicy.adminAllowList</c>, E14 §3.11
    /// step 5, DR-0234), on top of those of the setting <c>Colorfly:Security:Scope:AdminAllowList</c>. Empty by default.
    /// </summary>
    public IReadOnlyList<string> AdminAllowList { get; init; } = [];

    /// <summary>
    /// Tiers, PII access and catalogue visibility per portal role (<c>settings_json.rolePolicy.roles</c>, E14 §3.11, DR-0233).
    /// <see cref="Tier3"/> follows from it: its roles are those whose tiers hold 3. PII masking (E15 FR-SEC-005) reads
    /// <see cref="RolePolicy.IsPiiUnmasked"/>. Not part of the JSON of the settings: <c>role-policy show</c> gives it.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public RolePolicy RolePolicy { get; init; } = RolePolicy.Default;
}

/// <param name="Enabled">Whether the agent may write its own SQL (Tier 3).</param>
/// <param name="Roles">Portal roles that may use Tier 3.</param>
public sealed record Tier3Settings(bool Enabled, IReadOnlyList<string> Roles);

/// <param name="MonthlyUsd">Limit for the model calls of one month in India, 0-100,000; with 0 no question is answered.</param>
public sealed record BudgetSettings(decimal MonthlyUsd);

public sealed record RateLimitSettings(
    int TenantRunsPerMinute, int TenantConcurrentRuns, int UserRunsPerMinute, int UserConcurrentRuns);

/// <param name="MorningTime">Time of day in India (IST) that "in the morning" stands for.</param>
public sealed record ScheduleSettings(TimeOnly MorningTime);

/// <param name="Channels">The delivery channels of the tenant: <c>email</c>, <c>whatsapp</c> (FR-TEN-014).</param>
public sealed record DeliverySettings(IReadOnlyList<string> Channels)
{
    /// <summary><c>document</c> (the file in the message) or <c>link</c> (a signed link for files without PII) [DR-0035].</summary>
    public string WhatsAppMode { get; init; } = "document";

    /// <summary>False masks personal data in every file sent by WhatsApp [DR-0131].</summary>
    public bool WhatsAppAllowPii { get; init; }
}

/// <param name="Reply"><c>auto</c> (language of the question) or <c>en</c>.</param>
public sealed record LanguageSettings(string Reply);
