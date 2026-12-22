using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Colorfly.Agent.Catalogue.Compile;
using Colorfly.Agent.Catalogue.Model;
using Colorfly.Agent.Catalogue.Specs;
using Colorfly.Agent.Core.Answers;
using Colorfly.Agent.Core.Audit;
using Colorfly.Agent.Core.Conversations;
using Colorfly.Agent.Core.Language;
using Colorfly.Agent.Core.Privacy;
using Colorfly.Agent.Core.Queries;
using Colorfly.Agent.Core.Results;
using Colorfly.Agent.Core.Runs;
using Colorfly.Agent.Core.Runs.Events;
using Colorfly.Agent.Core.Tenancy;
using Colorfly.Agent.Core.Tools;
using Microsoft.Extensions.Logging;

namespace Colorfly.Agent.Catalogue.Running;

/// <summary>Runs a checked query of Tier 1 or 2 with the row scope of the user, and describes its result (E06 §3.1, §3.2).</summary>
internal sealed partial class QueryRunner(
    ITenantQueryExecutor executor,
    ICompiledSqlCheck guard,
    IAiViews views,
    FreshnessReader freshness,
    IPiiTokenizer tokens,
    IAuditLog audit,
    ILogger<QueryRunner> logger)
{
    private readonly ScopeGuard scopeGuard = new(executor);

    /// <summary>Runs that have their warning already.</summary>
    private readonly ConditionalWeakTable<RunContext, List<string>> withoutDates = [];

    /// <summary>The days of a query; null for a report without a period.</summary>
    /// <param name="toolCall">The call.</param>
    /// <param name="view">The catalogue of the user.</param>
    /// <param name="spec">A checked query. Its time range, if any, is kept when <paramref name="range"/> is null.</param>
    /// <param name="range">The period as the model states it; null to keep the days of the query.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <exception cref="TimeRangeException">The period is not possible.</exception>
    public async Task<Periods?> PeriodsOfAsync(ToolCall toolCall, CatalogueView view, QuerySpec spec, TimeRange? range, CancellationToken ct)
    {
        if (new SpecChecker(view).Resolve(spec) is not { } query)
        {
            return null;
        }

        var frozen = range is null ? spec.TimeRange : null;
        return new(
            range ?? new(TimePreset.Today), frozen, toolCall.Today, await freshness.ReadAsync(toolCall.Run, ct),
            PeriodAnchor.Of(query.Metrics, view.Snapshot.Content));
    }

    /// <param name="toolCall">The call.</param>
    /// <param name="view">The catalogue of the user.</param>
    /// <param name="spec">The query from <see cref="SpecChecker"/>, with its days.</param>
    /// <param name="periods">From <see cref="PeriodsOfAsync"/>.</param>
    /// <param name="patched">For a follow-up.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <param name="exportRows">For a file: the row cap of exports. Null for an answer in the chat.</param>
    public async Task<ToolResult> RunAsync(
        ToolCall toolCall, CatalogueView view, QuerySpec spec, Periods? periods, PatchedSpec? patched, CancellationToken ct, int? exportRows = null)
    {
        var maxRows = exportRows ?? SpecChecker.MaxRows;
        var (run, checker) = (toolCall.Run, new SpecChecker(view));
        var scope = run.RequireScope();
        var query = checker.Resolve(spec);
        var report = spec.Kind == SpecKind.Report ? view.Report(spec.ReportId!) : null;
        var filters = checker.Plan(await ResolveTokensAsync(run, checker.FiltersOf(spec), ct));
        await scopeGuard.CheckAsync(run, view.Snapshot.Graph, filters, ct);

        var compiled = query is null
            ? ViewCompiler.Compile(report!, filters, maxRows, scope, view.Snapshot.Graph)
            : view.Snapshot.Compiler.Compile(new()
            {
                Metrics = query.Metrics,
                Dimensions = query.Dimensions,
                Filters = filters,
                Grain = query.Grain,
                Sort = query.Sort,
                MaxRows = query.Limit ?? maxRows,
                Periods = periods!,
                Scope = scope,
            });
        var violations = guard.Check(compiled.Sql, [.. compiled.Parameters.Select(parameter => parameter.Name)]);
        if (violations.Count > 0)
        {
            await AlertAsync(run, spec, violations);
            return ToolResult.Failure(new(SpecCodes.InternalCompile, "The query could not be written. Use another report or metric.", retryable: false));
        }

        compiled = compiled with { WithoutLoopJoins = LoopJoins.MayForbid(compiled.Sql, views) };
        var shaper = new ResultShaper(compiled.Columns, toolCall.Language);
        StoredResult stored;
        try
        {
            stored = await ExecuteAsync(compiled);
        }
        catch (QueryFailedException ex) when (compiled.WithoutLoopJoins && ex.SqlError == LoopJoins.NoPlanError)
        {
            // The plan of the query itself needs a loop join, for example for two distinct counts without a grouping.
            compiled = compiled with { WithoutLoopJoins = false };
            shaper = new ResultShaper(compiled.Columns, toolCall.Language);
            stored = await ExecuteAsync(compiled);
        }

        Task<StoredResult> ExecuteAsync(CompiledQuery text) => executor.ExecuteAsync(
            new(run, spec.Tier, exportRows is null ? QueryPurpose.Chat : QueryPurpose.Export, text.Text, text.Parameters) { ReportId = spec.ReportId, Limit = query?.Limit }, shaper, ct);

        var datasets = query is null ? report!.FreshnessDataset : [.. DatasetsOf(query.Metrics, view.Snapshot.Content).Distinct(StringComparer.Ordinal)];
        var dates = await freshness.ReadAsync(run, ct);
        var answer = new DataAnswer(spec with { ResultHandle = stored.Handle }, stored.ModelView, LabelsOf(toolCall, view, report, query, checker.FiltersOf(spec)))
        {
            Patched = patched,
            Units = [.. compiled.Columns.Where(column => column is { IsMeasure: true, Unit: not null }).Select(column => UnitOf(column, stored.ModelView))],
            DataAsOf = [.. datasets.Select(dataset => new DatasetDate(dataset, LastDayOf(dataset, dates.GetValueOrDefault(dataset), view.Snapshot.Content, toolCall.Today)))],
            DatesUnreadable = ReferenceEquals(dates, FreshnessReader.Unreadable),
            Kpi = KpiNames.ChoiceOf(spec, view, toolCall.Language),
            Scope = new(run.Caller.Role, run.Caller.UserId, scope.Node),
            IsDayUnknown = compiled.IsDayUnknown,
            ComparedWith = compiled.ComparedWith,
            OwnPeriods = compiled.OwnPeriods,
            ZeroBase = shaper.ZeroBase,
            NotLoaded = [.. compiled.Columns.Select(column => column.NotLoaded).OfType<NotLoaded>()],
            Additive = [.. compiled.Columns.Where(column => column.IsAdditive).Select(column => column.Name)],
        };
        var undated = answer.DataAsOf.Where(data => data.AsOf is null).Select(data => data.Dataset).ToList();
        if (dates is FreshnessReader.EarlierRead earlier)
        {
            // The read of this run timed out; the days come from the tenant's last good read of a few minutes ago.
            if (withoutDates.TryAdd(run, [.. datasets]))
            {
                await RecordAsync(run, "freshness.unavailable", new() { ["datasets"] = datasets, ["reason"] = "earlier_read", ["readAt"] = earlier.ReadAt });
            }
        }
        else if (undated.Count > 0 && withoutDates.TryAdd(run, undated))
        {
            await RecordAsync(run, "freshness.unavailable", new() { ["datasets"] = undated, ["reason"] = answer.DatesUnreadable ? "read_failed" : "no_date" });
        }

        return ToolResult.Success(NotesOf(answer, query)) with { Data = answer };
    }

    /// <summary>
    /// The values of tokens that the model uses as filter values (E15 UC-SEC-04 step 7): only from the map of this thread,
    /// and only here, right before the values are bound. The spec keeps the tokens, so no stored query has the values.
    /// </summary>
    /// <exception cref="SpecException">A token that this thread does not have, or a value with a token in it.</exception>
    private async Task<IReadOnlyList<QueryFilter>> ResolveTokensAsync(RunContext run, IReadOnlyList<QueryFilter> filters, CancellationToken ct)
    {
        if (!filters.Any(filter => filter.Values.Any(PiiTokens.HasAny)))
        {
            return filters;
        }

        var resolved = new List<QueryFilter>(filters.Count);
        for (var i = 0; i < filters.Count; i++)
        {
            var values = new List<string>(filters[i].Values.Count);
            foreach (var value in filters[i].Values)
            {
                values.Add(!PiiTokens.HasAny(value) ? value
                    : PiiTokens.IsToken(value) && await tokens.ResolveAsync(run.Caller, run.ThreadId, value, ct) is { } real ? real
                    : throw new SpecException(
                        SpecCodes.UnknownPiiToken,
                        "This token is not one of this conversation. Use a token exactly as a tool result of this conversation gave it, as the whole value.",
                        $"/filters/{i}/values"));
            }

            resolved.Add(filters[i] with { Values = values });
        }

        return resolved;
    }

    /// <summary>Only we can repair this, so an administrator has to know.</summary>
    private Task AlertAsync(RunContext run, QuerySpec spec, IReadOnlyList<string> violations)
    {
        var entry = spec.ReportId ?? string.Join(", ", spec.Metrics);
        LogRefused(entry, string.Join(", ", violations));
        return RecordAsync(run, "catalogue.query_refused", new() { ["entry"] = entry, ["tier"] = spec.Tier, ["rules"] = violations });
    }

    /// <summary>A warning for the administrators. A failure to write it does not change the answer.</summary>
    private async Task RecordAsync(RunContext run, string type, Dictionary<string, object?> payload)
    {
        payload["actorType"] = ActorType.System;
        try
        {
            await audit.WriteEventAsync(
                new(type, "system", AuditOutcome.Failed) { TenantId = run.Caller.TenantId, RunId = run.RunId.Value, Payload = payload },
                CancellationToken.None);
        }
        catch (AuditWriteException ex)
        {
            LogAlertFailed(type, ex.Message);
        }
    }

    /// <summary>The data date of a monthly dataset such as the targets is the 1st, but its figures are for the whole month.</summary>
    private static DateOnly? LastDayOf(string dataset, DateOnly? date, CatalogueContent content, DateOnly today)
    {
        if (date is not { } day || !content.Metrics.Values.Any(metric =>
                metric.Derived is null && metric.FreshnessDataset[0] == dataset && content.TimeDimensions[metric.TimeDimension].Mode == TimeMode.MonthText))
        {
            return date;
        }

        var end = day.AddDays(DateTime.DaysInMonth(day.Year, day.Month) - day.Day);
        return end < today ? end : today;
    }

    private static IEnumerable<string> DatasetsOf(IEnumerable<MetricEntry> metrics, CatalogueContent content) =>
        metrics.SelectMany(metric => metric.Derived is { } derived
            ? derived.Inputs.SelectMany(input => content.Metrics[input.Metric].FreshnessDataset)
            : metric.FreshnessDataset);

    private static QueryLabels LabelsOf(ToolCall toolCall, CatalogueView view, ReportEntry? report, MetricQuery? query, IReadOnlyList<QueryFilter> filters)
    {
        var language = toolCall.Language;
        var measures = query is null
            ? [.. report!.Output.Where(column => column.Unit is not null).Select(column => column.Label.In(language))]
            : query.Metrics.Select(metric => metric.Title.In(language)).ToList();
        var grouping = (query?.Dimensions ?? []).Select(dimension => dimension.Title.In(language)).ToList();
        if (query is { Grain: not TimeGrain.None })
        {
            grouping.Add(TimeGrains.LabelOf(query.Grain).In(language));
        }

        return new(
            report?.Title.In(language) ?? string.Join(KpiNames.And(language), measures), measures, grouping,
            [.. filters.Select(filter => filter.Dimension == FilterReader.Place
                ? new FilterLabel(filter.Dimension, language == ReplyLanguage.Hindi ? "स्थान" : "Place", filter.Op, [.. filter.Values.Select(value => value[(value.IndexOf(':', StringComparison.Ordinal) + 1)..])])
                : LabelOf(filter, view.Snapshot.Content.Dimensions[filter.Dimension], language))]);
    }

    private static FilterLabel LabelOf(QueryFilter filter, DimensionEntry dimension, ReplyLanguage language) =>
        new(filter.Dimension, dimension.Title.In(language), filter.Op, [.. filter.Values.Select(value => dimension.Pii == Pii.None && !PiiTokens.HasAny(value) ? value : "***")]);

    /// <summary>Money is shown in crore or lakh when its largest figure is (FR-ANS-010). The figures are those of the whole result.</summary>
    private static MeasureUnit UnitOf(OutputColumn column, ModelResultView view)
    {
        if (column.Unit != "INR")
        {
            return new(column.Name, column.Unit!, null);
        }

        var figures = view.Aggregates.GetValueOrDefault(column.Name);
        var most = Math.Max(Math.Abs(figures?.Max ?? 0), Math.Abs(figures?.Min ?? 0));
        return new(column.Name, column.Unit, IndianFormatter.ScaleOf(most));
    }

    /// <summary>What the model has to know besides the figures.</summary>
    private static JsonObject NotesOf(DataAnswer answer, MetricQuery? query)
    {
        var notes = new JsonObject();
        if (answer.ZeroBase.Count > 0)
        {
            // Rows as a number only: the samples show which ones.
            notes["zeroBase"] = new JsonArray([.. answer.ZeroBase.Select(item => (JsonNode)new JsonObject
            {
                ["column"] = item.Column,
                ["reason"] = item.Reason,
                ["rows"] = item.Rows.Count,
            })]);
        }

        if (answer.NotLoaded.Count > 0)
        {
            notes["notLoaded"] = new JsonArray([.. answer.NotLoaded.Select(missing => (JsonNode)new JsonObject
            {
                ["column"] = missing.Column,
                ["dataset"] = missing.Dataset,
                ["from"] = missing.Days.From.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                ["to"] = missing.Days.To.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                ["newestDay"] = missing.NewestDay?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),

                // As many days as were asked for, up to the newest day: "the last 3 months" when today's have no data yet.
                ["latestDays"] = missing.NewestDay is { } newest
                    ? new JsonObject
                    {
                        ["from"] = newest.AddDays(missing.Days.From.DayNumber - missing.Days.To.DayNumber).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                        ["to"] = newest.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    }
                    : null,
            })]);
        }

        if (query?.Metrics.Where(metric => metric.OpenDecision is not null).Select(metric => metric.Id).ToList() is { Count: > 0 } open)
        {
            notes["definitionToConfirm"] = JsonSerializer.SerializeToNode(open);
        }

        return notes;
    }

    [LoggerMessage(EventId = 6221, EventName = "catalogue.query_refused", Level = LogLevel.Error, Message = "The guard refused our own query for {Entry}: {Violations}. This is a defect of the compiler.")]
    private partial void LogRefused(string entry, string violations);

    [LoggerMessage(EventId = 6222, EventName = "catalogue.alert_failed", Level = LogLevel.Error, Message = "The audit event {Type} was not written: {Error}")]
    private partial void LogAlertFailed(string type, string error);
}
