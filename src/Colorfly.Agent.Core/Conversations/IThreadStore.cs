using Colorfly.Agent.Core.Runs;

namespace Colorfly.Agent.Core.Conversations;

/// <summary>
/// The threads of a user as the app lists, replays and deletes them (E03 §3.4, FR-API-014, FR-API-015). Every lookup is
/// bound to the tenant and the user of the caller; a deleted thread is like an unknown one. All methods throw
/// <see cref="RunStoreException"/> when the database cannot be used.
/// </summary>
public interface IThreadStore
{
    /// <summary>The threads of the caller that are not deleted, newest activity first; the id decides between equal times.</summary>
    /// <param name="caller">Owner of the threads.</param>
    /// <param name="after">Position of the last thread of the page before; null for the first page.</param>
    /// <param name="count">At most this many threads.</param>
    /// <param name="ct">Cancels the call.</param>
    Task<IReadOnlyList<ThreadInfo>> ListAsync(TenantUserContext caller, ThreadPosition? after, int count, CancellationToken ct);

    /// <summary>
    /// Messages of a thread of the caller, newest first, with their text and <c>colorfly.*</c> parts in their order. Tool
    /// calls and tool results are internal and never read here.
    /// </summary>
    /// <param name="caller">Owner of the thread.</param>
    /// <param name="threadId">The thread.</param>
    /// <param name="beforeSeq">Only messages before this one; null for the newest.</param>
    /// <param name="count">At most this many messages.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <exception cref="NotFoundException">Unknown, deleted, or not one of the caller.</exception>
    Task<IReadOnlyList<StoredMessage>> ReadMessagesAsync(TenantUserContext caller, string threadId, int? beforeSeq, int count, CancellationToken ct);

    /// <summary>
    /// Marks the thread as deleted, so that it is gone from the list and the replay at once, and notes a cancel request on
    /// its running run (UC-API-03). The purge removes the rest within 24 h (E04, FR-CONV-009).
    /// </summary>
    /// <returns>The runs that were still running; the caller stops them.</returns>
    /// <exception cref="NotFoundException">Unknown, already deleted, or not one of the caller.</exception>
    Task<IReadOnlyList<RunId>> DeleteAsync(TenantUserContext caller, string threadId, CancellationToken ct);
}

/// <param name="ThreadId">The thread.</param>
/// <param name="Title">The first 60 characters of its first question.</param>
/// <param name="CreatedAt">Start of the thread, UTC.</param>
/// <param name="LastActivityAt">Start or end of its newest run, UTC.</param>
public sealed record ThreadInfo(string ThreadId, string Title, DateTimeOffset CreatedAt, DateTimeOffset LastActivityAt)
{
    public ThreadPosition Position => new(LastActivityAt, ThreadId);
}

/// <summary>Where a page of threads ends: the sort key of its last thread.</summary>
public sealed record ThreadPosition(DateTimeOffset LastActivityAt, string ThreadId);

/// <param name="MessageId">The message.</param>
/// <param name="RunId">The run it belongs to.</param>
/// <param name="Role"><c>user</c> or <c>assistant</c>.</param>
/// <param name="Seq">Its number in the thread, from 1.</param>
/// <param name="Status"><c>complete</c>, <c>cancelled</c> or <c>error</c>.</param>
/// <param name="CreatedAt">When it was stored, UTC.</param>
/// <param name="Parts">Texts and <c>colorfly.*</c> parts in their order; may be empty.</param>
public sealed record StoredMessage(
    string MessageId, string RunId, string Role, int Seq, string Status, DateTimeOffset CreatedAt, IReadOnlyList<StoredPart> Parts);

/// <summary>A text, or a <c>colorfly.*</c> part with the JSON value of its event.</summary>
/// <param name="Text">What the user reads; null for a <c>colorfly.*</c> part.</param>
/// <param name="Name">Name of the event; null for a text.</param>
/// <param name="Json">Value of the event as it was stored; null for a text.</param>
public sealed record StoredPart(string? Text, string? Name, string? Json)
{
    /// <summary>For a <c>colorfly.file</c>: true when the file can no longer be downloaded (expired, deleted or lost).</summary>
    public bool FileGone { get; init; }
}
