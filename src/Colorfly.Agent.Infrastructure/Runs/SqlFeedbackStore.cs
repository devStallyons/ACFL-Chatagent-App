using Colorfly.Agent.Core.Conversations;
using Colorfly.Agent.Core.Runs;
using Colorfly.Agent.Infrastructure.Conversations;
using static Colorfly.Agent.Infrastructure.Runs.AgentDatabase;

namespace Colorfly.Agent.Infrastructure.Runs;

/// <summary>Feedback in <c>app.feedback</c>: one row per run, because only its owner can rate it.</summary>
internal sealed class SqlFeedbackStore(AgentDatabase database, IForeignReferenceLog references, TimeProvider time) : IFeedbackStore
{
    private const string StatusSql = "SELECT status FROM app.run WHERE run_id = @run AND tenant_id = @tenant AND user_id = @user;";

    // A review that has been done stays done. UPDLOCK keeps a second tap of the same user waiting.
    private const string SaveSql = """
        DECLARE @saved TABLE (id uniqueidentifier);
        UPDATE f
        SET rating = @rating,
            comment = @comment,
            updated_at = @now,
            review_status = CASE
                WHEN f.review_status IN ('Reviewed', 'Promoted', 'Dismissed') THEN f.review_status
                WHEN @rating = 'down' THEN 'New'
                WHEN f.review_status = 'New' THEN 'Closed'
                ELSE f.review_status END,
            cause = CASE
                WHEN f.review_status IN ('Reviewed', 'Promoted', 'Dismissed') THEN f.cause
                WHEN @rating = 'down' THEN NULL
                WHEN f.review_status = 'New' THEN N'user_reversed'
                ELSE f.cause END
        OUTPUT inserted.feedback_id INTO @saved
        FROM app.feedback AS f WITH (UPDLOCK, HOLDLOCK)
        WHERE f.run_id = @run AND f.user_id = @user AND f.tenant_id = @tenant;
        IF @@ROWCOUNT = 0
            INSERT INTO app.feedback (feedback_id, tenant_id, user_id, run_id, rating, comment, created_at, updated_at, review_status)
            OUTPUT inserted.feedback_id INTO @saved
            VALUES (NEWID(), @tenant, @user, @run, @rating, @comment, @now, @now, CASE WHEN @rating = 'down' THEN 'New' END);
        SELECT id FROM @saved;
        """;

    public Task<Guid?> SaveAsync(TenantUserContext caller, Feedback feedback, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(feedback);
        return database.UseAsync<Guid?>(
            caller,
            async connection =>
            {
                await using (var status = Command(connection, null, caller, StatusSql))
                {
                    AddText(status, "@run", 64, feedback.RunId.Value);
                    switch (await status.ExecuteScalarAsync(ct) as string)
                    {
                        case null:
                            throw await OwnedRows.NotFoundAsync(connection, caller, references, RefTypes.Run, feedback.RunId.Value, ct);
                        case "Running" or "Cancelled":
                            return null;
                    }
                }

                // A second request for the same run can be faster; UseAsync then runs all of this once more.
                await using var transaction = (Microsoft.Data.SqlClient.SqlTransaction)await connection.BeginTransactionAsync(ct);
                await using var save = Command(connection, transaction, caller, SaveSql);
                AddText(save, "@run", 64, feedback.RunId.Value);
                AddAnsi(save, "@rating", 4, feedback.Rating == FeedbackRating.Up ? "up" : "down");
                AddText(save, "@comment", Feedback.MaxCommentLength, feedback.Comment);
                AddTime(save, "@now", time.GetUtcNow());
                var id = (Guid)(await save.ExecuteScalarAsync(ct))!;
                await transaction.CommitAsync(ct);
                return id;
            },
            ct);
    }
}
