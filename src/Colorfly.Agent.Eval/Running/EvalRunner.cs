using System.Collections.Concurrent;
using System.Globalization;
using Colorfly.Agent.Core.AgentLoop;
using Colorfly.Agent.Core.Audit;
using Colorfly.Agent.Core.Llm;
using Colorfly.Agent.Core.Results;
using Colorfly.Agent.Core.Runs;
using Colorfly.Agent.Core.Tenancy;
using Colorfly.Agent.Core.Tools;
using Colorfly.Agent.Eval.Golden;
using Colorfly.Agent.Eval.Scoring;
using Microsoft.Extensions.Options;

namespace Colorfly.Agent.Eval.Running;

/// <inheritdoc cref="IEvalRunner"/>
/// <param name="agents">Gives the agent core. Only asked when the first question is sent.</param>
/// <param name="pipeline">Does what the API does around a question.</param>
/// <param name="references">Reads the expected results.</param>
/// <param name="results">Stored results.</param>
/// <param name="data">The data files of the agent.</param>
/// <param name="comparer">Compares results.</param>
/// <param name="gate">Decides about the release.</param>
/// <param name="evaluations">Stores the evaluation.</param>
/// <param name="runs">For the sign of life of this process.</param>
/// <param name="audit">Audit trail.</param>
/// <param name="meter">What this process has spent.</param>
/// <param name="versions">What is evaluated.</param>
/// <param name="instance">Name of this process.</param>
/// <param name="options">Settings.</param>
/// <param name="time">Clock.</param>
/// <param name="standIn">Set when a script plays the model.</param>
internal sealed class EvalRunner(
    Func<IAgentRunner> agents,
    RunPipeline pipeline,
    ReferenceRunner references,
    IResultStore results,
    IAgentDataSource data,
    IResultSetComparer comparer,
    IGate gate,
    IEvalRunStore evaluations,
    IRunStore runs,
    IAuditLog audit,
    SpendMeter meter,
    EvalVersions versions,
    EvalInstance instance,
    IOptions<EvalOptions> options,
    TimeProvider time,
    StandInModel? standIn = null) : IEvalRunner
{
    private const string StandInGate = "a stand-in played the model, so the gate stays blocked whatever the checks say";

    private static readonly TimeSpan BeatTime = TimeSpan.FromSeconds(20);

    /// <summary>From the specification (NFR-COST-001), for a database without any run of the model.</summary>
    internal static readonly CostEstimate PlannedCost = new(0, 0.05m, 0.13m);

    private readonly EvalOptions options = options.Value;
    private readonly QuestionScorer scorer = new(comparer, options.Value.NumericTolerance);

    public async Task<EvalPreview> PreviewAsync(EvalRunRequest request, IProgress<EvalProgress>? progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var items = request.Filter.Select(request.Set, request.Tenant);
        if (FindProblems(request) is { Count: > 0 } problems)
        {
            throw EvalFilter.Invalid("--set", string.Join("; ", problems));
        }

        await using var alive = new SignOfLife(runs, instance, time);
        var questions = items.SelectMany(item => item.Questions).ToList();
        var expected = await ReadReferencesAsync(request, questions, progress, ct);
        return new(
            [.. questions.Where(question => expected.ContainsKey(question.Id)).Select(question =>
            {
                var result = expected[question.Id];
                return new ReferenceCheck(
                    question.Id, question.Expected.Reference!.Kind, result.Table?.Rows.Count ?? 0, [.. result.Table?.Columns.Select(column => column.Name) ?? []],
                    result.Milliseconds, result.Problem);
            })],
            questions.Count,
            request.Repetitions,
            await evaluations.EstimateAsync(ModelId.Required, ct) ?? PlannedCost);
    }

    public async Task<EvalRunResult> RunAsync(EvalRunRequest request, IProgress<EvalProgress>? progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var items = request.Filter.Select(request.Set, request.Tenant);
        var problems = FindProblems(request);
        if (request.Gate && request.AllowSnapshotMismatch)
        {
            throw EvalFilter.Invalid("--gate", "a gate needs the snapshot of the set");
        }

        if (request.Gate && request.Repetitions < EvalOptions.MinGateRepetitions)
        {
            throw EvalFilter.Invalid("--repetitions", "a gate needs at least 3, because a question passes on most of them (BR-ADM-E14-08)");
        }

        if (request.Gate && request.Filter.IsPartial)
        {
            throw EvalFilter.Invalid("--gate", "a gate needs the full set: leave out --tags, --ids and --limit");
        }

        if (request.MaxCostUsd <= 0)
        {
            throw EvalFilter.Invalid("--max-cost-usd", "is required and must be more than 0");
        }

        var baseline = await FindBaselineAsync(request, ct);
        var run = new EvalRunResult(Guid.NewGuid(), EvalRunStatus.Running, GateResult.NotEvaluated)
        {
            SetVersion = request.Set.Version,
            SetSha256 = request.Set.Sha256,
            TenantIdentifier = request.Tenant.Identifier,
            StartedBy = request.Actor.Name,
            StartedAt = time.GetUtcNow(),
            Versions = versions,
            Repetitions = request.Repetitions,
            Gate = request.Gate,
            Filter = request.Filter,
            Stats = SetStats.Of([.. items.SelectMany(item => item.Questions)]),
            Thresholds = options.Gate,
            MaxCostUsd = request.MaxCostUsd,
        };
        if (problems.Count > 0)
        {
            run = run with
            {
                Status = EvalRunStatus.Invalid,
                GateResult = request.Gate ? GateResult.Blocked : GateResult.NotEvaluated,
                StopReason = EvalStopReasons.Invalid,
                Problems = problems,
                FinishedAt = time.GetUtcNow(),
            };
            await evaluations.StartAsync(run, request.Tenant, instance.Name, ct);
            await AuditAsync("eval.run.completed", run, request);
            return run;
        }

        await using var alive = new SignOfLife(runs, instance, time);
        await alive.BeatAsync(ct);
        if (!await evaluations.StartAsync(run, request.Tenant, instance.Name, ct))
        {
            throw EvalFilter.Invalid("--gate", "eval_in_progress: another gate run works on this tenant");
        }

        await AuditAsync("eval.run.started", run, request);
        return await WorkAsync(run, request, items, baseline, progress, ct);
    }

    /// <summary>Why the set cannot be used for this run (E14 §3.5, step 3).</summary>
    private static List<string> FindProblems(EvalRunRequest request)
    {
        var problems = new List<string>();
        var snapshot = request.Tenant.Settings.EvalSnapshotId;
        if (snapshot is null)
        {
            problems.Add("the tenant is not for evaluations: set the id of its frozen data with tenant update --eval-snapshot");
        }
        else if (snapshot != request.Set.SnapshotId && !request.AllowSnapshotMismatch)
        {
            problems.Add($"the tenant has the data {snapshot}, but the set is made for {request.Set.SnapshotId}");
        }

        if (request.Gate && SetStats.Of(request.Set.Questions).FindShortfalls() is { Count: > 0 } shortfalls)
        {
            problems.Add($"the set is too small for a release gate: {string.Join(", ", shortfalls)}");
        }

        return problems;
    }

    private async Task<(Guid Id, IReadOnlyDictionary<string, bool> Passed)?> FindBaselineAsync(EvalRunRequest request, CancellationToken ct)
    {
        EvalRunRow? row;
        switch (request.Baseline)
        {
            case EvalRunRequest.NoBaseline:
                return null;
            case EvalRunRequest.AcceptedBaseline:
                row = await evaluations.FindBaselineAsync(request.Set.Version, ct);
                if (row is null)
                {
                    return null;
                }

                break;
            default:
                row = Guid.TryParse(request.Baseline, out var id) ? await evaluations.GetAsync(id, ct) : null;
                if (row is null || row.Status != nameof(EvalRunStatus.Completed))
                {
                    throw EvalFilter.Invalid("--baseline", "must be accepted, none or the id of a completed evaluation");
                }

                if (row.Model != versions.Model)
                {
                    throw EvalFilter.Invalid("--baseline", "the run of a stand-in and one of the model cannot be compared");
                }

                break;
        }

        var answers = await evaluations.GetAnswersAsync(row.EvalRunId, ct);
        return (row.EvalRunId, answers.GroupBy(answer => answer.QuestionId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Count(answer => answer.Passed) >= (row.Repetitions + 2) / 2, StringComparer.Ordinal));
    }

    private async Task<EvalRunResult> WorkAsync(
        EvalRunResult run, EvalRunRequest request, IReadOnlyList<GoldenItem> items, (Guid Id, IReadOnlyDictionary<string, bool> Passed)? baseline,
        IProgress<EvalProgress>? progress, CancellationToken ct)
    {
        var questions = items.SelectMany(item => item.Questions).ToList();
        var work = new Work(run.EvalRunId, request, questions.Count * request.Repetitions, progress);
        string? stop = null;
        TenantAdminException? storeFailure = null;
        try
        {
            work.Expected = await ReadReferencesAsync(request, questions, progress, ct);
            stop = await AskAllAsync(work, items, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            stop = EvalStopReasons.Cancelled;
        }
        catch (TenantAdminException ex)
        {
            (stop, storeFailure) = (EvalStopReasons.Infrastructure, ex);
        }

        var answers = work.Answers.ToLookup(answer => answer.QuestionId, StringComparer.Ordinal);
        List<QuestionVerdict> verdicts =
        [
            .. questions.Select(question => new QuestionVerdict(question, [.. answers[question.Id].OrderBy(answer => answer.Repetition)], request.Repetitions)),
        ];
        var tier3 = request.Tenant.Settings.Tier3;
        var metrics = EvalMetrics.Of(verdicts, tier3.Enabled ? tier3.Roles : []) with { TotalCostUsd = meter.SpentUsd };
        var difference = baseline is { } before ? BaselineDiff.Of(before.Id, before.Passed, verdicts) : BaselineDiff.None;
        var decision = gate.Evaluate(metrics, difference, run.Stats, run.Thresholds);
        run = run with
        {
            Status = stop switch { null => EvalRunStatus.Completed, EvalStopReasons.Infrastructure => EvalRunStatus.Error, _ => EvalRunStatus.Cancelled },
            StopReason = stop,
            Problems = [.. ProblemsOf(stop, storeFailure, request), .. run is { Gate: true, IsStandIn: true } ? [StandInGate] : Array.Empty<string>()],
            Metrics = metrics,
            Baseline = difference,
            Decision = decision,
            GateResult = !run.Gate || stop == EvalStopReasons.Infrastructure ? GateResult.NotEvaluated
                : stop is not null || run.IsStandIn ? GateResult.Blocked // what a stand-in does can never let a release pass
                : decision.Result,
            Verdicts = [.. verdicts.Where(verdict => verdict.Answers.Count > 0)],
            NotReached = work.Total - work.Answers.Count,
            FinishedAt = time.GetUtcNow(),
        };
        if (storeFailure is null)
        {
            await evaluations.FinishAsync(run, CancellationToken.None);
            await AuditAsync(stop == EvalStopReasons.Cancelled ? "eval.run.cancelled" : "eval.run.completed", run, request);
        }

        return run;
    }

    private static IReadOnlyList<string> ProblemsOf(string? stop, TenantAdminException? storeFailure, EvalRunRequest request) => stop switch
    {
        EvalStopReasons.CostLimit => [string.Create(CultureInfo.InvariantCulture, $"stopped at the cost limit of {request.MaxCostUsd} USD; not all questions were asked")],
        EvalStopReasons.Cancelled => ["cancelled; not all questions were asked"],
        EvalStopReasons.Infrastructure => [storeFailure?.Message ?? "too many questions ended in an infrastructure error; run it again"],
        _ => [],
    };

    /// <summary>All expected results before the first question: nothing is spent on a set that does not work.</summary>
    private async Task<IReadOnlyDictionary<string, ReferenceResult>> ReadReferencesAsync(
        EvalRunRequest request, IEnumerable<GoldenQuestion> questions, IProgress<EvalProgress>? progress, CancellationToken ct)
    {
        var expected = new ConcurrentDictionary<string, ReferenceResult>(StringComparer.Ordinal);
        await Parallel.ForEachAsync(
            questions.Where(question => question.Expected.Reference is not null),
            new ParallelOptions { MaxDegreeOfParallelism = options.Concurrency, CancellationToken = ct },
            async (question, token) =>
            {
                var result = await references.RunAsync(ContextOf(request, question, NewId("evt"), "eval/reference"), question, token);
                expected[question.Id] = result;
                progress?.Report(new(result.Problem is { } problem
                    ? $"reference {question.Id}: {problem}"
                    : string.Create(CultureInfo.InvariantCulture, $"reference {question.Id}: {result.Table!.Rows.Count} rows in {result.Milliseconds} ms")));
            });
        return expected;
    }

    /// <summary>Starts the questions, as many at a time as allowed. Gives the reason when it stopped before the end.</summary>
    private async Task<string?> AskAllAsync(Work work, IReadOnlyList<GoldenItem> items, CancellationToken ct)
    {
        // Infrastructure errors that exceed the share cancel the rest: it would cost money for a run without a result.
        using var giveUp = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var waiting = new Queue<(GoldenItem Item, int Repetition)>(
            Enumerable.Range(1, work.Request.Repetitions).SelectMany(repetition => items.Select(item => (item, repetition))));
        var active = new List<Task>();
        var estimate = standIn is null ? (await evaluations.EstimateAsync(ModelId.Required, ct) ?? PlannedCost).HighUsd : 0;
        try
        {
            while (waiting.Count > 0 || active.Count > 0)
            {
                // Those that are under way will cost something too, so the limit is passed by one question at most.
                while (waiting.Count > 0 && active.Count < options.Concurrency && !IsOver(work, active.Count * Math.Max(estimate, AverageOf(work))) && !giveUp.IsCancellationRequested)
                {
                    var (item, repetition) = waiting.Dequeue();
                    active.Add(AskAsync(work, item, repetition, giveUp));
                }

                if (active.Count == 0)
                {
                    break;
                }

                var done = await Task.WhenAny(active);
                active.Remove(done);
                await done;
            }
        }
        catch
        {
            await giveUp.CancelAsync();
            await Task.WhenAll(active).ContinueWith(static _ => { }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            if (ct.IsCancellationRequested || !work.TooManyInfraErrors)
            {
                throw;
            }
        }

        return work.TooManyInfraErrors ? EvalStopReasons.Infrastructure : work.Answers.Count < work.Total ? EvalStopReasons.CostLimit : null;
    }

    private bool IsOver(Work work, decimal underWay) => meter.SpentUsd + underWay >= work.Request.MaxCostUsd;

    private decimal AverageOf(Work work) => work.Asked == 0 ? 0 : meter.SpentUsd / work.Asked;

    /// <summary>A question, or a chain in one thread.</summary>
    private async Task AskAsync(Work work, GoldenItem item, int repetition, CancellationTokenSource giveUp)
    {
        var ct = giveUp.Token;
        var thread = NewId("evt");
        foreach (var question in item.Questions)
        {
            var reference = work.Expected.GetValueOrDefault(question.Id);
            EvalAnswer answer;
            if (reference?.Problem is { } problem && !item.IsChain)
            {
                // The answer could not be judged, so it is not paid for. A step is asked: the next one builds on it.
                answer = Unasked(question, repetition, reference, problem);
            }
            else if (IsOver(work, 0))
            {
                return;
            }
            else
            {
                work.CountAsked();
                answer = await AnswerAsync(work, question, reference, thread, repetition, ct);
            }

            await evaluations.AddAnswerAsync(work.EvalRunId, answer, CancellationToken.None);
            work.Add(answer, options.Gate.MaxInfraErrorShare);
            if (work.TooManyInfraErrors)
            {
                await giveUp.CancelAsync();
                return;
            }
        }
    }

    private static EvalAnswer Unasked(GoldenQuestion question, int repetition, ReferenceResult reference, string problem) =>
        new(question.Id, repetition, reference.IsInfraError ? EvalOutcomes.Error : EvalOutcomes.NotAsked)
        {
            IsInfraError = reference.IsInfraError,
            FailureReason = reference.IsInfraError ? FailureReasons.Error : FailureReasons.InvalidReference,
            Difference = problem,
        };

    private async Task<EvalAnswer> AnswerAsync(
        Work work, GoldenQuestion question, ReferenceResult? reference, string thread, int repetition, CancellationToken ct)
    {
        var (ended, usage, usd) = await AskOnceAsync(work, question, thread, repetition, ct);
        if (ended.Error == RunErrorCode.LlmUnavailable)
        {
            work.Progress?.Report(new($"{question.Id}: the model is not available, once more in {options.RetrySeconds} s"));
            await Task.Delay(TimeSpan.FromSeconds(options.RetrySeconds), time, ct);
            var (again, moreUsage, moreUsd) = await AskOnceAsync(work, question, thread, repetition, ct);
            (ended, usage, usd) = (again, LlmUsage.Add(usage, moreUsage), usd + moreUsd);
        }

        var answer = new EvalAnswer(question.Id, repetition, ended.Outcome is { } outcome ? RunOutcomes.NameOf(outcome.Kind) : EvalOutcomes.Error)
        {
            ActualTier = ended.Outcome?.Tier,
            TokensIn = usage.Input,
            TokensCacheRead = usage.CacheRead,
            TokensCacheWrite = usage.CacheWrite,
            TokensOut = usage.Output,
            CostUsd = usd,
            FirstTextMs = (int?)ended.FirstText?.TotalMilliseconds,
            TotalMs = (int)ended.Total.TotalMilliseconds,
            RunId = ended.Context.RunId.Value,
        };
        if (ended.Error is { } error)
        {
            answer = answer with
            {
                ErrorCode = RunErrorCodes.NameOf(error),
                IsInfraError = ended.IsStoreError || error is RunErrorCode.LlmUnavailable or RunErrorCode.TenantDbUnavailable,
                FailureReason = FailureReasons.Error,
                Difference = ended.Reason,
            };
        }
        else
        {
            var journal = ended.Context.Journal;
            try
            {
                var actual = journal.AnsweredSpec?.ResultHandle is { } handle ? await ReferenceRunner.ReadAsync(results, ended.Context.Caller, handle, ct) : null;
                var queries = journal.Read().Parts.Count(part => part.Type == MessagePartType.ToolCall
                    && data.Current.Tools.Any(tool => tool.Kind == ToolKind.Data && tool.Name == part.Name));
                var (failure, difference) = scorer.Score(question.Expected, answer.Outcome, queries, ended.Parts, reference?.Table, actual, journal.RefusalCategory);
                answer = answer with
                {
                    Passed = failure is null,
                    FailureReason = failure,
                    Difference = failure == FailureReasons.InvalidReference ? reference?.Problem : difference,
                    TierMatch = question.Expected.Tier is { } tier && answer.Outcome == EvalOutcomes.Answered ? tier == answer.ActualTier : null,
                };
            }
            catch (RunStoreException ex)
            {
                answer = answer with { IsInfraError = true, FailureReason = FailureReasons.Error, Difference = ex.Message };
            }
        }

        work.Progress?.Report(new(string.Create(
            CultureInfo.InvariantCulture,
            $"{question.Id} ({repetition}): {(answer.Passed ? "passed" : $"FAILED, {answer.FailureReason}")}, {answer.Outcome}, tier {answer.ActualTier?.ToString(CultureInfo.InvariantCulture) ?? "-"}, {answer.TotalMs} ms, {meter.SpentUsd:0.000} USD so far")));
        return answer;
    }

    private async Task<(PipelineResult Ended, LlmUsage Usage, decimal Usd)> AskOnceAsync(
        Work work, GoldenQuestion question, string thread, int repetition, CancellationToken ct)
    {
        var context = ContextOf(work.Request, question, thread, standIn is null ? "eval" : "eval/stand-in");
        standIn?.Expect(context.RunId, question, repetition);
        var turn = new UserTurn(question.Question);
        var ended = await pipeline.RunAsync(context, turn, (sink, token) => agents().RunAsync(context, turn, sink, token), ct);
        var (usage, usd) = meter.Of(context.RunId);
        return (ended, usage, usd);
    }

    private RunContext ContextOf(EvalRunRequest request, GoldenQuestion question, string thread, string client)
    {
        var identity = request.Identities[question.UserRef];
        return new(new(NewId("evr")), thread, new(request.Tenant, identity.UserCode, identity.Role, client), time.GetUtcNow()) { IsEval = true, AsOf = question.AsOf };
    }

    private static string NewId(string prefix) => $"{prefix}_{Guid.NewGuid():N}";

    private async Task AuditAsync(string type, EvalRunResult run, EvalRunRequest request)
    {
        try
        {
            await audit.WriteEventAsync(
                new(type, request.Actor.Name, run.Status is EvalRunStatus.Running or EvalRunStatus.Completed ? AuditOutcome.Succeeded : AuditOutcome.Failed)
                {
                    TenantId = request.Tenant.TenantId,
                    Payload = new Dictionary<string, object?>
                    {
                        ["osUser"] = request.Actor.OsUser,
                        ["evalRunId"] = run.EvalRunId,
                        ["setVersion"] = run.SetVersion,
                        ["model"] = run.Versions.Model,
                        ["repetitions"] = run.Repetitions,
                        ["gate"] = run.Gate,
                        ["partial"] = run.Filter.IsPartial,
                        ["maxCostUsd"] = run.MaxCostUsd,
                        ["status"] = run.Status.ToString(),
                        ["stopReason"] = run.StopReason,
                        ["gateResult"] = run.GateResult.ToString(),
                        ["costUsd"] = run.Metrics?.TotalCostUsd,
                    },
                },
                CancellationToken.None);
        }
        catch (AuditWriteException ex)
        {
            throw new TenantAdminException(TenantAdminError.AuditUnavailable, ex.Message);
        }
    }

    /// <summary>What the questions under way share.</summary>
    private sealed class Work(Guid evalRunId, EvalRunRequest request, int total, IProgress<EvalProgress>? progress)
    {
        private int asked;
        private int infraErrors;

        public Guid EvalRunId => evalRunId;

        public EvalRunRequest Request => request;

        /// <summary>Questions in all repetitions.</summary>
        public int Total => total;

        public IProgress<EvalProgress>? Progress => progress;

        public IReadOnlyDictionary<string, ReferenceResult> Expected { get; set; } = new Dictionary<string, ReferenceResult>();

        public ConcurrentBag<EvalAnswer> Answers { get; } = [];

        public int Asked => asked;

        public bool TooManyInfraErrors { get; private set; }

        public void CountAsked() => Interlocked.Increment(ref asked);

        public void Add(EvalAnswer answer, decimal maxShare)
        {
            Answers.Add(answer);
            if (answer.IsInfraError && Interlocked.Increment(ref infraErrors) > maxShare * total)
            {
                TooManyInfraErrors = true;
            }
        }
    }

    /// <summary>Tells the instances of the service that this process is alive. They end the runs of a silent one.</summary>
    private sealed class SignOfLife : IAsyncDisposable
    {
        private readonly IRunStore runs;
        private readonly string name;
        private readonly CancellationTokenSource ended = new();
        private readonly Task loop;

        public SignOfLife(IRunStore runs, EvalInstance instance, TimeProvider time)
        {
            this.runs = runs;
            name = instance.Name;
            loop = LoopAsync(time);
        }

        public async Task BeatAsync(CancellationToken ct)
        {
            try
            {
                await runs.BeatAsync(name, ct);
            }
            catch (RunStoreException)
            {
                // The next store that needs the database says so.
            }
        }

        public async ValueTask DisposeAsync()
        {
            await ended.CancelAsync();
            await loop;
            ended.Dispose();
        }

        private async Task LoopAsync(TimeProvider time)
        {
            try
            {
                while (true)
                {
                    await BeatAsync(ended.Token);
                    await Task.Delay(BeatTime, time, ended.Token);
                }
            }
            catch (OperationCanceledException)
            {
                // The evaluation has ended.
            }
        }
    }
}
