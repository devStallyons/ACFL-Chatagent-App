using Colorfly.Agent.Core.Tenancy;
using Colorfly.Agent.Eval.Scoring;

namespace Colorfly.Agent.Eval.Running;

/// <summary>Evaluations in the agent database (E14 §6). Every method throws <see cref="TenantAdminException"/> when it cannot be used.</summary>
public interface IEvalRunStore
{
    /// <summary>Stores a run that begins, or one that is invalid from the start.</summary>
    /// <param name="run">The run.</param>
    /// <param name="tenant">Its tenant.</param>
    /// <param name="instance">The process that works on it.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>False when another gate run works on the tenant.</returns>
    Task<bool> StartAsync(EvalRunResult run, TenantContext tenant, string instance, CancellationToken ct);

    Task AddAnswerAsync(Guid evalRunId, EvalAnswer answer, CancellationToken ct);

    Task FinishAsync(EvalRunResult run, CancellationToken ct);

    /// <summary>The newest runs first.</summary>
    /// <param name="tenantId">Only of this tenant.</param>
    /// <param name="limit">At most so many.</param>
    /// <param name="ct">Cancels the call.</param>
    Task<IReadOnlyList<EvalRunRow>> ListAsync(Guid? tenantId, int limit, CancellationToken ct);

    /// <summary>Null when there is no such run.</summary>
    Task<EvalRunRow?> GetAsync(Guid evalRunId, CancellationToken ct);

    Task<IReadOnlyList<EvalAnswer>> GetAnswersAsync(Guid evalRunId, CancellationToken ct);

    /// <summary>The accepted run of this version, else the newest accepted one of another version.</summary>
    Task<EvalRunRow?> FindBaselineAsync(string setVersion, CancellationToken ct);

    /// <summary>Makes a run the baseline of its set version, in place of the one before (BR-ADM-E14-14).</summary>
    /// <exception cref="TenantAdminException"><c>not_passed</c>: it did not pass the gate with the full set.</exception>
    Task<EvalRunRow> AcceptAsync(Guid evalRunId, Actor actor, CancellationToken ct);

    /// <summary>What a question cost in the runs of the real model so far; null without one.</summary>
    Task<CostEstimate?> EstimateAsync(string model, CancellationToken ct);
}

/// <summary>A row of <c>app.eval_run</c>.</summary>
public sealed record EvalRunRow(
    Guid EvalRunId, string SetVersion, Guid TenantId, string Model, int Repetitions, bool Gate, string? FilterJson, string Status, string? StopReason,
    string? GateResult, string? MetricsJson, decimal CostUsd, decimal? MaxCostUsd, Guid? BaselineRunId, string StartedBy, DateTimeOffset StartedAt,
    DateTimeOffset? FinishedAt, DateTimeOffset? AcceptedAt, string? AcceptedBy, bool IsBaseline);
