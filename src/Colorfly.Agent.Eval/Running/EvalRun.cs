using System.Text.Json.Serialization;
using Colorfly.Agent.Core.Tenancy;
using Colorfly.Agent.Eval.Golden;
using Colorfly.Agent.Eval.Scoring;

namespace Colorfly.Agent.Eval.Running;

/// <summary>Asks the agent the questions of a golden set and scores the answers (E14 §3.5).</summary>
public interface IEvalRunner
{
    /// <summary>
    /// Runs the evaluation to its end, stores it and gives the result. A cancelled run keeps what it has.
    /// </summary>
    /// <param name="request">What to ask.</param>
    /// <param name="progress">Told about every reference and answer.</param>
    /// <param name="ct">Cancels the run.</param>
    /// <exception cref="TenantAdminException">The request is not valid, another gate run works on the tenant, or a store cannot be used. No question was asked.</exception>
    Task<EvalRunResult> RunAsync(EvalRunRequest request, IProgress<EvalProgress>? progress, CancellationToken ct);

    /// <summary>Runs the references of a set and nothing else. Never calls the model.</summary>
    Task<EvalPreview> PreviewAsync(EvalRunRequest request, IProgress<EvalProgress>? progress, CancellationToken ct);
}

/// <param name="Set">The questions.</param>
/// <param name="Tenant">The evaluation tenant.</param>
/// <param name="Identities">Who the users of the questions are.</param>
/// <param name="Actor">For the audit trail.</param>
public sealed record EvalRunRequest(GoldenSet Set, TenantContext Tenant, IdentityMap Identities, Actor Actor)
{
    public int Repetitions { get; init; } = 1;

    public EvalFilter Filter { get; init; } = new();

    /// <summary>Decide about a release. Needs the full set and its snapshot.</summary>
    public bool Gate { get; init; }

    public bool AllowSnapshotMismatch { get; init; }

    /// <summary><c>accepted</c>, <c>none</c> or the id of a run.</summary>
    public string Baseline { get; init; } = AcceptedBaseline;

    /// <summary>No new question is started once the run has cost this much.</summary>
    public decimal MaxCostUsd { get; init; }

    public const string AcceptedBaseline = "accepted";
    public const string NoBaseline = "none";
}

/// <summary>Which questions are asked. A chain is always asked as a whole.</summary>
public sealed record EvalFilter
{
    /// <summary>Questions with one of these tags; empty for all.</summary>
    public IReadOnlyList<string> Tags { get; init; } = [];

    /// <summary>Ids of questions, chains or steps; empty for all.</summary>
    public IReadOnlyList<string> Ids { get; init; } = [];

    /// <summary>At most so many questions, the steps of chains included.</summary>
    public int? Limit { get; init; }

    public bool IsPartial => Tags.Count > 0 || Ids.Count > 0 || Limit is not null;

    /// <exception cref="TenantAdminException">An id or tag is in no question, or nothing is left.</exception>
    public IReadOnlyList<GoldenItem> Select(GoldenSet goldenSet, TenantContext tenant)
    {
        ArgumentNullException.ThrowIfNull(goldenSet);
        ArgumentNullException.ThrowIfNull(tenant);
        var items = goldenSet.Items.Where(item => item.Questions.All(question => question.TenantScope == GoldenQuestion.AllTenants
            || question.TenantScope.Split(',', StringSplitOptions.TrimEntries).Contains(tenant.Identifier, StringComparer.Ordinal))).ToList();
        RequireKnown("--tags", Tags, tag => items.Exists(item => item.Questions.Any(question => question.HasTag(tag))));
        RequireKnown("--ids", Ids, id => items.Exists(item => HasId(item, id)));
        var selected = new List<GoldenItem>();
        var count = 0;
        foreach (var item in items.Where(item => (Tags.Count == 0 || Tags.Any(tag => item.Questions.Any(question => question.HasTag(tag))))
            && (Ids.Count == 0 || Ids.Any(id => HasId(item, id)))))
        {
            if (count + item.Questions.Count <= (Limit ?? int.MaxValue))
            {
                selected.Add(item);
                count += item.Questions.Count;
            }
        }

        return selected.Count > 0 ? selected : throw Invalid("--set", "no question is left for this tenant and these options");

        static bool HasId(GoldenItem item, string id) => item.Id == id || item.Questions.Any(question => question.Id == id);

        static void RequireKnown(string option, IReadOnlyList<string> values, Predicate<string> isKnown)
        {
            if (values.FirstOrDefault(value => !isKnown(value)) is { } unknown)
            {
                throw Invalid(option, $"{unknown} is in no question of the set");
            }
        }
    }

    internal static TenantAdminException Invalid(string field, string message) =>
        new(TenantAdminError.ValidationFailed, "Nothing was asked.") { Fields = [new(field, message)] };
}

/// <param name="Text">One line for the console, without data.</param>
public sealed record EvalProgress(string Text);

[JsonConverter(typeof(JsonStringEnumConverter<EvalRunStatus>))]
public enum EvalRunStatus
{
    Running,
    Completed,

    /// <summary>The set does not fit the tenant or the gate. Nothing was asked.</summary>
    Invalid,

    /// <summary>Too many infrastructure errors.</summary>
    Error,

    /// <summary>Stopped by the operator or the cost limit.</summary>
    Cancelled,
}

/// <summary>Values of <c>eval_run.stop_reason</c>.</summary>
public static class EvalStopReasons
{
    public const string CostLimit = "cost_limit";
    public const string Cancelled = "cancelled";
    public const string Infrastructure = "infrastructure";
    public const string Invalid = "invalid";

    /// <summary>The process ended without a word.</summary>
    public const string Lost = "lost";
}

/// <summary>What was evaluated.</summary>
/// <param name="Model">Id of the model, or <see cref="StandIn"/>.</param>
/// <param name="BuildSha">Commit of the program.</param>
/// <param name="PromptVersion">Version of the prompts.</param>
/// <param name="ToolVersion">Version of the tools.</param>
/// <param name="CatalogueVersion">Version of the reports and metrics.</param>
public sealed record EvalVersions(string Model, string BuildSha, string PromptVersion, string ToolVersion, string CatalogueVersion)
{
    /// <summary>A script played the model. Says nothing about the agent.</summary>
    public const string StandIn = "stand-in";
}

/// <summary>A run with everything that the reports show.</summary>
public sealed record EvalRunResult(Guid EvalRunId, EvalRunStatus Status, GateResult GateResult)
{
    public string? StopReason { get; init; }

    /// <summary>For people: why the run is invalid or stopped.</summary>
    public IReadOnlyList<string> Problems { get; init; } = [];

    public required string SetVersion { get; init; }

    public required string SetSha256 { get; init; }

    public required string TenantIdentifier { get; init; }

    public required string StartedBy { get; init; }

    public required DateTimeOffset StartedAt { get; init; }

    public DateTimeOffset? FinishedAt { get; init; }

    public required EvalVersions Versions { get; init; }

    public required int Repetitions { get; init; }

    public required bool Gate { get; init; }

    public required EvalFilter Filter { get; init; }

    public required SetStats Stats { get; init; }

    public required GateThresholds Thresholds { get; init; }

    public decimal MaxCostUsd { get; init; }

    /// <summary>Null when no question was asked.</summary>
    public EvalMetrics? Metrics { get; init; }

    public BaselineDiff Baseline { get; init; } = BaselineDiff.None;

    /// <summary>The checks of the gate. Also printed when the run does not decide, to show how far the agent is.</summary>
    public GateDecision? Decision { get; init; }

    public IReadOnlyList<QuestionVerdict> Verdicts { get; init; } = [];

    /// <summary>Questions nobody asked because the run was stopped.</summary>
    public int NotReached { get; init; }

    public bool IsStandIn => Versions.Model == EvalVersions.StandIn;
}

/// <summary>What a run would do.</summary>
/// <param name="References">One per question that needs one.</param>
/// <param name="Questions">Questions the model would be asked in one repetition.</param>
/// <param name="Repetitions">Repetitions.</param>
/// <param name="Cost">What one question costs.</param>
public sealed record EvalPreview(IReadOnlyList<ReferenceCheck> References, int Questions, int Repetitions, CostEstimate Cost)
{
    public int ModelQuestions => Questions * Repetitions;
}

/// <param name="QuestionId">The question.</param>
/// <param name="Kind">How the expected result is read.</param>
/// <param name="Rows">Rows of the result.</param>
/// <param name="Columns">Columns of the result.</param>
/// <param name="Milliseconds">How long it took.</param>
/// <param name="Problem">Why there is no expected result; null when there is.</param>
public sealed record ReferenceCheck(string QuestionId, ReferenceKind Kind, int Rows, IReadOnlyList<string> Columns, int Milliseconds, string? Problem);

/// <summary>What a question costs, from the runs so far.</summary>
/// <param name="Runs">Runs of the real model it is based on; 0 for the planning figures of the specification.</param>
/// <param name="AverageUsd">Average of a question.</param>
/// <param name="HighUsd">Nine of ten questions cost less.</param>
public sealed record CostEstimate(int Runs, decimal AverageUsd, decimal HighUsd);
