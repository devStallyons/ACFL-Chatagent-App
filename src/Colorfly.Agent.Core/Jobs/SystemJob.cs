namespace Colorfly.Agent.Core.Jobs;

/// <summary>
/// A named piece of background or platform-admin work that reads or writes the rows of more than one tenant, and so the
/// only work allowed on the system connection of the agent DB (login <c>colorfly_ops</c>, BR-SEC-E15-13, FR-SEC-009).
/// Every use is audited with <see cref="Name"/> (event <c>security.system_connection</c>). The list is closed: no other
/// name opens a system connection. Request code of <c>/v1</c> never takes one: an architecture test allows these
/// fields only in the job classes it names (TC-SEC-070).
/// </summary>
public sealed class SystemJob
{
    private SystemJob(string name) => Name = name;

    /// <summary>Stable name in the audit trail, at most 64 characters.</summary>
    public string Name { get; }

    // E03 §8.2: runs left running by a crashed instance.
    public static readonly SystemJob OrphanSweep = new("runs.orphan-sweep");

    // E13: daily usage roll-up and budget alerts of every tenant.
    public static readonly SystemJob UsageRollup = new("cost.usage-rollup");

    // E04: the retention purge of threads and result sets of every tenant (DR-0076).
    public static readonly SystemJob ConversationPurge = new("conversations.purge");

    // E09: expired export files.
    public static readonly SystemJob FilePurge = new("exports.file-purge");

    // E12: transcripts past their retention.
    public static readonly SystemJob VoicePurge = new("voice.purge");

    // E10: delivery maintenance, sending, status webhooks, opt-outs and WhatsApp replies.
    public static readonly SystemJob DeliveryMaintenance = new("delivery.maintenance");
    public static readonly SystemJob DeliverySend = new("delivery.send");
    public static readonly SystemJob DeliveryWebhook = new("delivery.webhook");

    // E10/E13: alerts of the platform (a WhatsApp template, the daily limit of the number), which belong to no tenant.
    public static readonly SystemJob PlatformAlerts = new("alerts.platform");

    // E09/E10: a download by signed link, which names a file and no tenant (BR-EXP-E09-37).
    public static readonly SystemJob DeliverySignedLink = new("delivery.signed-link");

    // E11: dispatch and execution of schedules.
    public static readonly SystemJob ScheduleDispatch = new("schedules.dispatch");
    public static readonly SystemJob ScheduleRun = new("schedules.run");
    public static readonly SystemJob SchedulePauseSync = new("schedules.pause-sync");

    // E08: the evaluation harness (admin CLI): run rows by id, the baseline of a set and the cost of past runs of every tenant.
    public static readonly SystemJob EvalRuns = new("eval.runs");

    // E14: platform-admin work on the admin listener that lists or changes the rows of several tenants.
    public static readonly SystemJob AdminFeedbackReview = new("admin.feedback-review");
    public static readonly SystemJob AdminDelivery = new("admin.delivery");

    // E13: audit verify (weekly job and admin CLI) and the daily ledger digest; they read the ledger of every tenant.
    public static readonly SystemJob AuditVerify = new("audit.verify");
    public static readonly SystemJob LedgerDigestExport = new("audit.ledger-digest-export");

    /// <summary>Every name that may open a system connection.</summary>
    public static IReadOnlyList<SystemJob> All { get; } =
    [
        OrphanSweep, UsageRollup, ConversationPurge, FilePurge, VoicePurge, DeliveryMaintenance, DeliverySend, DeliveryWebhook, PlatformAlerts, DeliverySignedLink,
        ScheduleDispatch, ScheduleRun, SchedulePauseSync, EvalRuns, AdminFeedbackReview, AdminDelivery, AuditVerify, LedgerDigestExport,
    ];

    /// <summary>Whether <paramref name="name"/> is one of <see cref="All"/>.</summary>
    public static bool IsKnown(string? name) => All.Any(job => string.Equals(job.Name, name, StringComparison.Ordinal));

    public override string ToString() => Name;
}
