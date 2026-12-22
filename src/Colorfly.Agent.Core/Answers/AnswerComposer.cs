using System.Diagnostics;
using Colorfly.Agent.Core.AgentLoop;
using Colorfly.Agent.Core.Audit;
using Colorfly.Agent.Core.Results;
using Colorfly.Agent.Core.Runs;
using Colorfly.Agent.Core.Runs.Events;
using Microsoft.Extensions.Logging;

namespace Colorfly.Agent.Core.Answers;

/// <summary>
/// Sends a data answer (E08 §3.1): interpretation line, warning for generated SQL, text, table and chart, each with its
/// remarks behind it. Figures come from the stored result only. Without any figures there is one fixed sentence instead.
/// </summary>
/// <param name="pictures">Draws the PNG of a chart; null where there is no renderer, and then <c>pngUrl</c> stays null.</param>
public sealed partial class AnswerComposer(
    IResultStore results,
    IAgentDataSource files,
    IAuditLog audit,
    AnswerOptions options,
    TimeProvider time,
    ILogger<AnswerComposer> logger,
    IChartPictures? pictures = null) : IAnswerComposer
{
    private static readonly TimeSpan AuditTime = TimeSpan.FromSeconds(5);

    public async Task ComposeAsync(ComposeRequest request, IRunEventSink events, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(events);
        using var span = AgentTelemetry.Source.StartActivity("ans.compose");
        var started = time.GetTimestamp();
        var words = files.Current.TextsOf(request.Language);
        var texts = new NoticeTexts(words.Notices, request.Language);
        var answer = request.Answer;

        // Both are read before the first event, so that a lost result never leaves half an answer behind.
        var page = answer.IsEmpty
            ? null
            : await results.GetPageAsync(request.Run.Caller, answer.View.ResultHandle, 0, options.InlineRowLimit, ct);
        var table = new TableBuilder(answer, texts, Privacy.PiiMasker.SeesPii(request.Run.Caller));
        var chart = page is null ? new(null, null) : await ChartOfAsync(request, page, table, texts, ct);
        string? pngStatus = null;

        await events.SendAsync(request.Interpretation, ct);
        if (answer.Spec.Tier == 3)
        {
            await NoticeAsync(NoticeLevel.Warning, NoticeCode.Tier3Unverified, texts.Get("tier3"));
        }

        if (page is null)
        {
            await SendTextAsync(EmptyTexts.Of(answer, texts));
        }
        else
        {
            await SendFiguresAsync(page);
        }

        await RecordAsync(request, page, chart, pngStatus, span, time.GetElapsedTime(started));

        async Task SendFiguresAsync(ResultPage rows)
        {
            if (request.Notice is { } fallback)
            {
                await events.SendAsync(fallback, ct);
            }

            if (request.Narrative is { Length: > 0 } narrative)
            {
                await SendTextAsync(EmptyTexts.WithMissingTarget(PlainText.Of(narrative, options.NarrativeMaxChars), answer, texts));
            }

            var (part, hasNumbersAsText) = table.Build(rows, TitleOf(answer, words, texts));
            await events.SendAsync(part, ct);
            if (hasNumbersAsText)
            {
                await NoticeAsync(NoticeLevel.Info, NoticeCode.ValuesAsText, texts.Get("values_as_text"));
            }

            if (part.Truncated)
            {
                await NoticeAsync(NoticeLevel.Info, NoticeCode.Truncated, texts.Fill("truncated", ("rows", IndianFormatter.Number(part.TotalRows))));
            }

            if (part.Page.HasMore)
            {
                await NoticeAsync(NoticeLevel.Info, NoticeCode.InlineLimit, texts.Fill(
                    "inline_limit", ("shown", IndianFormatter.Number(part.Rows.Count)), ("total", IndianFormatter.Number(part.TotalRows))));
            }

            if (chart.Chart is { } drawn)
            {
                // After the table, so that a slow picture holds back nothing else (E08 §3.1 step 9, 9b).
                (var picture, pngStatus) = await WithPictureAsync(request, drawn, ct);
                await events.SendAsync(picture, ct);
            }
            else if (chart.HasTooManyPoints)
            {
                await NoticeAsync(NoticeLevel.Info, NoticeCode.ChartSkipped, texts.Get("chart_skipped"));
            }
        }

        Task NoticeAsync(NoticeLevel level, NoticeCode code, string text) => events.SendAsync(new NoticePart(level, code, text), ct);

        Task SendTextAsync(string text) => events.SendTextAsync(TextChunks.Of(text, ct), ct);
    }

    /// <summary>
    /// The chart with the address of its PNG, or without one when the drawing fails or takes longer than
    /// <c>Answer:Charts:PngRenderTimeoutMs</c>: native widgets draw from the spec (9b). Only the user's cancel stops the answer.
    /// </summary>
    private async Task<(ChartPart Chart, string Status)> WithPictureAsync(ComposeRequest request, ChartPart chart, CancellationToken ct)
    {
        if (pictures is null)
        {
            return (chart, "not_rendered");
        }

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromMilliseconds(options.Charts.PngRenderTimeoutMs));
        try
        {
            var url = await pictures.SaveAsync(request.Run, chart, request.Answer.Spec.Tier, request.Language, limit.Token);
            return (chart with { PngUrl = url }, "rendered");
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            LogPictureFailed(request.Run.RunId.Value, ex is OperationCanceledException ? "timeout" : ex.GetType().Name);
            return (chart with { PngUrl = null }, "failed");
        }
    }

    private static string TitleOf(DataAnswer answer, LanguageTexts words, NoticeTexts texts)
    {
        var title = InterpretationBuilder.TitleOf(answer, words.Interpretation);
        return answer.Covered is { } period ? $"{title}, {texts.Period(period.From, period.To)}" : title;
    }

    /// <summary>All rows are needed for the "Other" part, not only those of the table.</summary>
    private async Task<ChartResult> ChartOfAsync(ComposeRequest request, ResultPage page, TableBuilder table, NoticeTexts texts, CancellationToken ct)
    {
        if (request.Display is not { } wish || !options.Charts.Enabled)
        {
            return new(null, null);
        }

        var rows = page.Rows;
        if (page.TotalRows > rows.Count && wish.Chart != "none")
        {
            var all = new List<object?[]>(page.TotalRows);
            var reader = await results.OpenReaderAsync(request.Run.Caller, request.Answer.View.ResultHandle, ct);
            await foreach (var row in reader.Rows.WithCancellation(ct))
            {
                all.Add(row);
            }

            rows = all;
        }

        return new ChartBuilder(request.Answer, table, texts, options.Charts).Build(wish, page.Columns, rows);
    }

    /// <summary>Counts and kinds only. Never throws: the answer is already with the user.</summary>
    private async Task RecordAsync(ComposeRequest request, ResultPage? page, ChartResult chart, string? pngStatus, Activity? span, TimeSpan elapsed)
    {
        var (run, answer) = (request.Run, request.Answer);
        var payload = new Dictionary<string, object?>
        {
            ["tier"] = answer.Spec.Tier,
            ["totalRows"] = answer.View.RowCount,
            ["rowsInline"] = page?.Rows.Count ?? 0,
            ["truncated"] = answer.View.Truncated,
            ["notLoaded"] = answer.NotLoaded.Select(missing => missing.Dataset).Distinct(StringComparer.Ordinal).ToList(),
            ["chartKind"] = chart.Chart is { } drawn ? KindOf(drawn.Kind) : null,
            ["chartRejectedReason"] = chart.Reason,
            ["pngStatus"] = pngStatus,
            ["narrativeCheck"] = answer.IsEmpty ? "skipped" : request.Notice is null ? "pass" : "fallback",
            ["replyLanguage"] = Language.ReplyLanguages.TagOf(request.Language),
            ["durationMs"] = (int)elapsed.TotalMilliseconds,
        };
        foreach (var (name, value) in payload.Where(entry => entry.Value is string or int or bool))
        {
            span?.SetTag("colorfly.answer." + name, value);
        }

        using var limit = new CancellationTokenSource(AuditTime);
        try
        {
            await audit.WriteEventAsync(
                new AuditEvent("answer.composed", run.Caller.UserId, AuditOutcome.Succeeded) { TenantId = run.Caller.TenantId, RunId = run.RunId.Value, Payload = payload },
                limit.Token);
        }
        catch (Exception ex) when (ex is AuditWriteException or OperationCanceledException)
        {
            LogNotAudited(run.RunId.Value, ex.GetType().Name);
        }
    }

    private static string KindOf(ChartKind kind) => kind == ChartKind.StackedBar ? "stackedBar" : kind.ToString().ToLowerInvariant();

    [LoggerMessage(EventId = 8001, EventName = "answer.not_audited", Level = LogLevel.Error, Message = "The answer of run {runId} was sent but not audited: {error}")]
    private partial void LogNotAudited(string runId, string error);

    [LoggerMessage(EventId = 8002, EventName = "answer.png_failed", Level = LogLevel.Warning, Message = "The chart of run {runId} is sent without its picture: {error}")]
    private partial void LogPictureFailed(string runId, string error);
}
