using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Colorfly.Agent.Catalogue;
using Colorfly.Agent.Core.Answers;
using Colorfly.Agent.Core.Conversations;
using Colorfly.Agent.Core.Queries;
using Colorfly.Agent.Core.Runs;
using Colorfly.Agent.Core.Runs.Events;
using Colorfly.Agent.Core.Tools;
using Microsoft.Extensions.Options;

namespace Colorfly.Agent.Infrastructure.Queries;

/// <summary>
/// The tool <c>run_guarded_sql</c>. A run has one first attempt and some corrections (FR-SQL-009); after the last one it
/// ends with <c>QUERY_REJECTED</c>.
/// </summary>
internal sealed class GuardedSqlTool(
    Tier3Pipeline pipeline,
    TenantQueryExecutor executor,
    TenantQueryRunner alerts,
    ICatalogue catalogue,
    IOptions<QueryOptions> options,
    TimeProvider time) : IToolBackend
{
    /// <summary>BR-AGT-002: wherever the result is shown.</summary>
    private const string Label = "Generated, not verified";

    private readonly ConditionalWeakTable<RunContext, Attempts> attempts = [];

    public string Name => ToolNames.RunGuardedSql;

    public async Task<ToolResult> ExecuteAsync(ToolCall toolCall, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(toolCall);
        var run = toolCall.Run;

        // Checked again here: who may not use Tier 3 is never offered the tool. This does not count as an attempt.
        if (!ToolRegistry.MayUseTier3(run.Caller))
        {
            return ToolResult.Failure(new(
                Tier3Errors.NotAvailable, "SQL is not available for this user. Use a report or a metric, or ask a question.", retryable: false));
        }

        run.RequireScope();
        var sql = toolCall.Arguments.GetProperty("sql").GetString()!;
        var purpose = toolCall.Arguments.GetProperty("purpose").GetString()!.Trim();
        var own = attempts.GetOrCreateValue(run);
        var allowed = options.Value.Tier3.MaxCorrections + 1;
        if (own.Count >= allowed)
        {
            return ToolResult.Failure(new(
                Tier3Errors.NotAvailable, "No more SQL in this run. Answer with the results you have.", retryable: false));
        }

        own.Count++;
        var hash = HashOf(sql);
        var outcome = own.Failed.Contains(hash)
            ? await RejectRepeatedAsync(run, sql, own.Count)
            : await pipeline.RunAsync(run, sql, QueryPurpose.Chat, own.Count, ct);
        var left = allowed - own.Count;
        if (outcome.Failure is { } failure)
        {
            own.Failed.Add(hash);
            if (left > 0)
            {
                return ToolResult.Failure(failure.ToToolError(own.Count, left));
            }

            await alerts.AlertAsync("sql.tier3_exhausted", run.Caller.Tenant, run.RunId.Value, new()
            {
                ["attempts"] = own.Count,
                ["lastCode"] = failure.Code,
                ["lastRules"] = failure.Rules,
            });
            throw new RunFailedException(RunErrorCode.QueryRejected, $"The SQL of the model failed {own.Count} times, the last time with {failure.Code}.");
        }

        var view = outcome.Result!.ModelView;
        var result = ToolResult.Success(new DataAnswer(
            new()
            {
                Kind = SpecKind.Sql,
                Sql = outcome.Sql,
                Purpose = purpose,
                CatalogueVersion = catalogue.For(run).Version,
                ResultHandle = outcome.Result.Handle,
            },
            view,
            new(purpose, [.. view.Columns.Where(column => column.Type is ColumnType.WholeNumber or ColumnType.DecimalNumber).Select(column => column.Label)], [], [])));
        result.Body["label"] = Label;
        result.Body["attempt"] = own.Count;
        result.Body["correctionsLeft"] = left;
        return result;
    }

    /// <summary>The model sent a statement again that had failed: that counts, but it is not run.</summary>
    private async Task<Tier3Outcome> RejectRepeatedAsync(RunContext run, string sql, int number)
    {
        await executor.LogRejectedAsync(new(run, 3, QueryPurpose.Chat, sql, sql, time.GetUtcNow())
        {
            Attempt = new(number, sql, """{"accepted":false,"code":"SAME_SQL_REPEATED"}""", null),
            ErrorCode = Tier3Errors.Repeated,
        });
        return new(null, null, new(Tier3Errors.Repeated, "This query has already failed. Change it, or answer without it.", [Tier3Errors.Repeated]));
    }

    /// <summary>White space does not make a statement a different one.</summary>
    private static string HashOf(string sql) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join(' ', sql.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)))));

    /// <summary>What a run has tried. The loop runs one query at a time.</summary>
    private sealed class Attempts
    {
        public int Count { get; set; }

        public HashSet<string> Failed { get; } = new(StringComparer.Ordinal);
    }
}
