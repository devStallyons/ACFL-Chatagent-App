using Colorfly.Agent.Core.Tenancy;

namespace Colorfly.Agent.Core.Privacy;

/// <summary>What an erasure did, or would do in a dry run (E15 UC-SEC-11 step 5).</summary>
/// <param name="Pseudonym">
/// <c>erased:</c> and 22 characters (BR-SEC-E15-14): what audit readers show in the place of the user from now on.
/// </param>
/// <param name="DryRun">True when nothing was changed.</param>
/// <param name="Counts">Rows per entity, in the order of <see cref="IUserEraser.Entities"/>.</param>
public sealed record ErasureReport(string Pseudonym, bool DryRun, IReadOnlyList<KeyValuePair<string, int>> Counts)
{
    public int this[string entity] => Counts.FirstOrDefault(count => count.Key == entity).Value;
}

/// <summary>
/// Erases the personal data of one user of a tenant (E15 UC-SEC-11, NFR-PRIV-004): the content of the threads, results,
/// files, PII token maps, contacts, schedules, confirmations and feedback comments are deleted; the rows other records
/// refer to (threads, runs, files, deliveries, feedback, transcriptions) keep no content and carry the pseudonym in the
/// place of the user id. The audit tables cannot be changed (append-only ledger, BR-AUD-E13-05): their readers show the
/// pseudonym for every row of the user from before the erasure.
/// </summary>
public interface IUserEraser
{
    public const int MaxUser = 128;
    public const int MaxTicket = 100;

    /// <summary>The entities of <see cref="ErasureReport.Counts"/>.</summary>
    public static readonly IReadOnlyList<string> Entities =
    [
        "threads", "messages", "summaries", "lastQuerySpecs", "results", "piiTokens", "files", "confirmations", "contacts", "schedules",
        "feedback", "deliveries", "runs", "voiceTranscriptions", "users", "auditRuns", "auditEvents",
    ];

    /// <param name="tenant">The tenant.</param>
    /// <param name="userId">USER_CODE or DealerCode, as the app sends it (compared with case).</param>
    /// <param name="ticket">The erasure request, for the audit trail.</param>
    /// <param name="actor">The platform admin.</param>
    /// <param name="dryRun">Only count.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <exception cref="TenantAdminException">
    /// A wrong argument, a run of the user is still going (CONFLICT: it is asked to stop, nothing is erased), the audit
    /// trail is not available (nothing is erased) or the agent database cannot be used.
    /// </exception>
    /// <remarks>Throws an options validation error when the erasure key <c>Colorfly:Privacy:ErasureKey</c> is not set.</remarks>
    Task<ErasureReport> EraseAsync(TenantContext tenant, string userId, string ticket, Actor actor, bool dryRun, CancellationToken ct);
}
