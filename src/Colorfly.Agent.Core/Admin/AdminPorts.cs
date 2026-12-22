namespace Colorfly.Agent.Core.Admin;

/// <summary>One page of a list of the admin API and CLI (E14 §5.1).</summary>
/// <param name="Items">The items of the page.</param>
/// <param name="Page">Number of the page, from 1.</param>
/// <param name="PageSize">Items per page, 1-200.</param>
/// <param name="Total">Items of all pages.</param>
public sealed record AdminPage<T>(IReadOnlyList<T> Items, int Page, int PageSize, int Total);

/// <summary>Paging of the admin lists (E14 §5.1): <c>?page=1&amp;pageSize=50</c>, at most 200 per page.</summary>
public static class AdminPaging
{
    public const int MaxPageSize = 200;
    public const int DefaultPageSize = 50;

    /// <summary>The page of a list that is complete in memory.</summary>
    public static AdminPage<T> Of<T>(IReadOnlyCollection<T> all, int page, int pageSize)
    {
        ArgumentNullException.ThrowIfNull(all);
        return new([.. all.Skip((page - 1) * pageSize).Take(pageSize)], page, pageSize, all.Count);
    }
}

/// <summary>A background job, as the Hangfire dashboard showed it before CON-027 removed every admin GUI.</summary>
/// <param name="Id">Job id.</param>
/// <param name="Queue">Queue the job runs in.</param>
/// <param name="Name">Type and method of the job, without arguments (they can hold ids of users).</param>
/// <param name="State">Hangfire state: Enqueued, Scheduled, Processing, Succeeded, Failed, Deleted or Awaiting.</param>
/// <param name="CreatedAt">When the job was created.</param>
/// <param name="StateAt">When it got its present state.</param>
public sealed record JobInfo(string Id, string Queue, string Name, string State, DateTimeOffset CreatedAt, DateTimeOffset? StateAt)
{
    /// <summary>
    /// For a Failed job that ended with an <see cref="AdminJobException"/>: its code and detail, such as
    /// <c>registry_not_found: …</c>. Null otherwise: other exceptions can quote data.
    /// </summary>
    public string? Error { get; init; }
}

/// <summary>The filters of the job list, the same for the admin API and the CLI.</summary>
public static partial class JobFilters
{
    /// <summary>Null when the filters are valid, else the field and what is wrong.</summary>
    public static (string Field, string Issue)? Problem(string? queue, string? state) =>
        queue is not null && !QueuePattern().IsMatch(queue) ? ("queue", "must have 1 to 50 characters a-z, 0-9, _ or -")
        : state is not null && !IJobMonitor.States.Contains(state, StringComparer.Ordinal) ? ("status", $"must be one of {string.Join(", ", IJobMonitor.States)}")
        : null;

    [System.Text.RegularExpressions.GeneratedRegex("^[a-z0-9_-]{1,50}\\z", System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex QueuePattern();
}

/// <summary>Reads the state of the background jobs (BR-ADM-E14-01: <c>GET /admin/v1/jobs</c> and <c>jobs list</c>).</summary>
public interface IJobMonitor
{
    public static readonly IReadOnlyList<string> States = ["Enqueued", "Scheduled", "Processing", "Succeeded", "Failed", "Deleted", "Awaiting"];

    /// <param name="queue">Only jobs of this queue; null for all.</param>
    /// <param name="state">Only jobs in this state (one of <see cref="States"/>); null for all.</param>
    /// <param name="page">From 1.</param>
    /// <param name="pageSize">1-200.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The newest jobs first.</returns>
    /// <exception cref="Tenancy.TenantAdminException">The agent database cannot be used.</exception>
    Task<AdminPage<JobInfo>> ListAsync(string? queue, string? state, int page, int pageSize, CancellationToken ct);
}

/// <summary>The stored answer of a mutating admin call with an <c>Idempotency-Key</c> (E14 §5.1).</summary>
/// <param name="Status">HTTP status; null while the first call is still running.</param>
/// <param name="ContentType">Content type of the body; null without a body.</param>
/// <param name="Body">The body as stored, null without one.</param>
/// <param name="Headers">Response headers worth repeating, such as <c>ETag</c> and <c>Location</c>.</param>
/// <param name="RequestHash">SHA-256 of method, path and body of the first call.</param>
public sealed record StoredResponse(int? Status, string? ContentType, string? Body, IReadOnlyDictionary<string, string> Headers, byte[] RequestHash);

/// <summary>Keys of the header <c>Idempotency-Key</c>, kept for 24 h per admin key.</summary>
public interface IIdempotencyStore
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(24);

    /// <summary>
    /// Claims the key for a new call. Returns null when the call may run, else what is stored for the key: the answer of
    /// the first call, or a record without status while that call is still running.
    /// </summary>
    /// <exception cref="Tenancy.TenantAdminException">The agent database cannot be used.</exception>
    Task<StoredResponse?> ClaimAsync(string adminKeyId, string key, byte[] requestHash, CancellationToken ct);

    /// <summary>Stores the answer of the call that claimed the key.</summary>
    Task CompleteAsync(string adminKeyId, string key, StoredResponse response, CancellationToken ct);

    /// <summary>Frees the key when the call failed in a way that a repetition may fix (a 5xx).</summary>
    Task ReleaseAsync(string adminKeyId, string key, CancellationToken ct);
}

/// <summary>
/// An admin job ended for a known reason, such as <c>registry_not_found</c>. The job is Failed, and <c>GET /admin/v1/jobs</c>
/// shows the message, which starts with the code; the CLI, which runs the same work at once, prints it.
/// </summary>
/// <param name="code">Lower snake case, for example <c>registry_not_found</c>.</param>
/// <param name="detail">What went wrong; never a name of a server, database or login.</param>
public sealed class AdminJobException(string code, string detail) : Exception($"{code}: {detail}")
{
    public string Code { get; } = code;

    public string Detail { get; } = detail;
}
