using Colorfly.Agent.Core.AgentLoop;
using Colorfly.Agent.Core.Conversations;
using Colorfly.Agent.Core.Language;
using Colorfly.Agent.Core.Queries;
using Colorfly.Agent.Core.Results;
using Colorfly.Agent.Core.Runs;
using Colorfly.Agent.Core.Tools;
using Colorfly.Agent.Eval.Golden;
using Colorfly.Agent.Eval.Scoring;
using Colorfly.Agent.Infrastructure.Queries;

namespace Colorfly.Agent.Eval.Running;

/// <param name="Table">Null when there is a problem.</param>
/// <param name="Problem">Why the reference gives nothing to compare with. Never has data.</param>
/// <param name="Milliseconds">How long it took.</param>
/// <param name="IsInfraError">The database was not there: the question is not to blame.</param>
internal sealed record ReferenceResult(ResultTable? Table, string? Problem, int Milliseconds, bool IsInfraError);

/// <summary>
/// Reads the expected result of a question through the same tools, guard, row scope and read-only connection as an answer
/// (BR-ADM-E14-04). Each is a run of its own with an audit record. Never calls the model.
/// </summary>
internal sealed class ReferenceRunner(
    RunPipeline pipeline, IAgentDataSource data, IEnumerable<IToolBackend> backends, Tier3Pipeline sql, IResultStore results)
{
    public const string ReportTool = "answer_with_report";
    public const string MetricTool = "query_metric";

    /// <summary>More rows than this are no good yardstick (DR-0148).</summary>
    public const int MaxRows = 5_000;

    /// <param name="context">A new run for the user of the question, at its time.</param>
    /// <param name="question">A question with a reference.</param>
    /// <param name="ct">Cancels the evaluation.</param>
    public async Task<ReferenceResult> RunAsync(RunContext context, GoldenQuestion question, CancellationToken ct)
    {
        var reference = question.Expected.Reference!;
        if (reference.Kind == ReferenceKind.Csv)
        {
            var (csv, problem) = CsvTable.Read(reference.Csv!);
            return new(csv, problem is null ? null : $"the CSV file {problem}", 0, false);
        }

        ResultTable? table = null;
        var ended = await pipeline.RunAsync(
            context,
            new($"Reference of {question.Id}"),
            async (_, token) =>
            {
                var (handle, tier) = reference.Kind == ReferenceKind.Sql
                    ? (await RunSqlAsync(context, reference.Sql!, token), 3)
                    : (await RunToolAsync(context, question, reference, token), reference.Kind == ReferenceKind.Report ? 1 : 2);
                table = await ReadAsync(results, context.Caller, handle, token);
                return new RunOutcome(RunOutcomeKind.Answered, tier);
            },
            ct);
        var time = (int)ended.Total.TotalMilliseconds;
        return ended.Error is { } error
            ? new(null, $"{RunErrorCodes.NameOf(error)}: {ended.Reason}", time, ended.IsStoreError || error == RunErrorCode.TenantDbUnavailable)
            : table!.Truncated || table.Rows.Count > MaxRows
                ? new(null, $"it gives more rows than an answer may have ({table.Rows.Count} read)", time, false)
                : new(table, null, time, false);
    }

    /// <summary>All rows of a stored result.</summary>
    public static async Task<ResultTable> ReadAsync(IResultStore results, TenantUserContext caller, string handle, CancellationToken ct)
    {
        var reader = await results.OpenReaderAsync(caller, handle, ct);
        var rows = new List<object?[]>(reader.TotalRows);
        await foreach (var row in reader.Rows.WithCancellation(ct))
        {
            rows.Add(row);
        }

        return new([.. reader.Columns.Select(column => new ComparedColumn(column.Name, column.Type) { Pii = column.Pii })], rows) { Truncated = reader.Truncated };
    }

    private async Task<string> RunSqlAsync(RunContext context, string text, CancellationToken ct)
    {
        var outcome = await sql.RunAsync(context, text, QueryPurpose.Chat, 1, ct);
        return outcome.Result?.Handle ?? throw Rejected(outcome.Failure!.Code, outcome.Failure.Message);
    }

    private async Task<string> RunToolAsync(RunContext context, GoldenQuestion question, Reference reference, CancellationToken ct)
    {
        var name = reference.Kind == ReferenceKind.Report ? ReportTool : MetricTool;
        var tool = data.Current.Tools.First(tool => tool.Name == name);
        var (arguments, error) = SchemaValidator.Check(tool.Schema, reference.Arguments!.Value);
        if (error is not null)
        {
            throw Rejected(error.Code, error.Message);
        }

        try
        {
            var result = await backends.First(backend => backend.Name == name).ExecuteAsync(
                new(context, arguments, question.Question, IndiaTime.DateOf(question.AsOf), ReplyLanguage.English, LastQuery: null), ct);
            context.Journal.AnsweredSpec = result.Data?.Spec; // for the audit record
            return result.Data?.View.ResultHandle ?? throw Rejected(result.Error?.Code ?? "NO_DATA", result.Error?.Message ?? "the tool gave no data");
        }
        catch (Exception ex) when (ex is NotFoundException or TimeRangeException)
        {
            throw Rejected(ex.GetType().Name, ex is TimeRangeException ? ex.Message : "it names something that does not exist");
        }
    }

    private static RunFailedException Rejected(string code, string message) => new(RunErrorCode.QueryRejected, $"{code}, {message}");
}
