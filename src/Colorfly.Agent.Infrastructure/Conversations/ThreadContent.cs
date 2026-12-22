namespace Colorfly.Agent.Infrastructure.Conversations;

/// <summary>
/// The SQL that removes the content of threads, for the retention purge (E04 UC-CONV-06) and the erasure of a user
/// (E15 UC-SEC-11). It runs inside the caller's transaction, on the threads of a table variable <c>@threads</c>
/// (<c>tenant_id</c>, <c>thread_id</c>), with <c>@now</c> bound.
/// </summary>
/// <remarks>
/// The thread rows and the rows of their runs stay: model calls, queries, feedback and the usage of the day refer to the
/// runs, and E13 keeps them (E04 §3.6 step 3). A thread loses its title and gets <c>purged_at</c>; files of its runs go to
/// <c>Expired</c> at once (no download any more), and the hourly file purge deletes their bytes and marks them
/// <c>Deleted</c> (UC-EXP-05). The counters <c>@pii</c>, <c>@messages</c>, <c>@summaries</c>, <c>@specs</c>, <c>@results</c>,
/// <c>@confirmations</c>, <c>@files</c> and <c>@purged</c> hold the rows of each entity.
/// </remarks>
internal static class ThreadContent
{
    /// <summary>Declares <c>@threads</c>.</summary>
    public const string Declare =
        """
        SET XACT_ABORT ON;
        DECLARE @threads TABLE (tenant_id uniqueidentifier NOT NULL, thread_id nvarchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL PRIMARY KEY);
        DECLARE @pii int, @messages int, @summaries int, @specs int, @results int, @confirmations int, @files int, @purged int;
        """;

    public const string Delete =
        """
        DELETE m FROM app.pii_token_map AS m JOIN @threads AS t ON t.tenant_id = m.tenant_id AND t.thread_id = m.thread_id;
        SET @pii = @@ROWCOUNT;

        DELETE p FROM app.message_part AS p
        JOIN app.message AS g ON g.message_id = p.message_id
        JOIN @threads AS t ON t.thread_id = g.thread_id AND t.tenant_id = g.tenant_id;
        DELETE g FROM app.message AS g JOIN @threads AS t ON t.thread_id = g.thread_id AND t.tenant_id = g.tenant_id;
        SET @messages = @@ROWCOUNT;

        DELETE s FROM app.conversation_summary AS s JOIN @threads AS t ON t.thread_id = s.thread_id AND t.tenant_id = s.tenant_id;
        SET @summaries = @@ROWCOUNT;

        DELETE q FROM app.last_query_spec AS q JOIN @threads AS t ON t.thread_id = q.thread_id AND t.tenant_id = q.tenant_id;
        SET @specs = @@ROWCOUNT;

        DELETE c FROM app.result_chunk AS c
        JOIN app.result_set AS r ON r.handle = c.handle
        JOIN @threads AS t ON t.thread_id = r.thread_id AND t.tenant_id = r.tenant_id;
        DELETE r FROM app.result_set AS r JOIN @threads AS t ON t.thread_id = r.thread_id AND t.tenant_id = r.tenant_id;
        SET @results = @@ROWCOUNT;

        DELETE c FROM app.confirmation AS c JOIN @threads AS t ON t.thread_id = c.thread_id AND t.tenant_id = c.tenant_id;
        SET @confirmations = @@ROWCOUNT;

        UPDATE f SET status = 'Expired', expires_at = IIF(f.expires_at < @now, f.expires_at, @now)
        FROM app.[file] AS f
        JOIN app.run AS r ON r.run_id = f.run_id
        JOIN @threads AS t ON t.thread_id = r.thread_id AND t.tenant_id = r.tenant_id
        WHERE f.status <> 'Deleted';
        SET @files = @@ROWCOUNT;

        UPDATE h SET title = N'', purged_at = @now, deleted_at = ISNULL(h.deleted_at, @now)
        FROM app.thread AS h JOIN @threads AS t ON t.thread_id = h.thread_id AND t.tenant_id = h.tenant_id;
        SET @purged = @@ROWCOUNT;
        """;

    /// <summary>The counters, in this order: threads, messages, summaries, lastQuerySpecs, results, piiTokens, files, confirmations.</summary>
    public const string SelectCounts = "@purged, @messages, @summaries, @specs, @results, @pii, @files, @confirmations";

    public static readonly string[] CountNames = ["threads", "messages", "summaries", "lastQuerySpecs", "results", "piiTokens", "files", "confirmations"];
}
