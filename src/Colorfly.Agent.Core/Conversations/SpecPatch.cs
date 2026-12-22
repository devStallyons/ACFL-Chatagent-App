using Colorfly.Agent.Core.Runs;
using Colorfly.Agent.Core.Runs.Events;

namespace Colorfly.Agent.Core.Conversations;

/// <summary>
/// A change to the last query: the input of the tool <c>refine_last_query</c> (E05 §5.1.5), from which it can be read
/// directly with <see cref="QuerySpecJson.Options"/>. Null means unchanged. There is no field for a tenant, a user, a
/// result handle or SQL (FR-SEC-002). Schema: <c>contracts/internal/spec-patch.v1.json</c>.
/// </summary>
public sealed record SpecPatch
{
    /// <summary>Dimension ids whose filters go away. Happens before <see cref="AddFilters"/>, so both together replace one.</summary>
    public IReadOnlyList<string>? RemoveFilters { get; init; }

    public IReadOnlyList<QueryFilter>? AddFilters { get; init; }

    public TimeRange? SetTimeRange { get; init; }

    /// <summary>All dimensions of the changed query, not only the new ones.</summary>
    public IReadOnlyList<string>? SetDimensions { get; init; }

    public TimeGrain? SetTimeGrain { get; init; }

    /// <summary>All metrics of the changed query.</summary>
    public IReadOnlyList<string>? SetMetrics { get; init; }

    /// <summary>For a report: the parameters to change; the others stay.</summary>
    public IReadOnlyList<SpecParameter>? SetParameters { get; init; }

    public IReadOnlyList<QuerySort>? SetSort { get; init; }

    public int? SetLimit { get; init; }
}

public sealed record SpecParameter(string Name, string Value);

/// <summary>Applies a follow-up to the last query (E04 §3.4).</summary>
public interface ISpecPatcher
{
    /// <summary>
    /// Changes a copy of the last query and checks the result, first its form and then with the catalogue. Nothing is
    /// stored: after the query has run, save it with <see cref="ILastQuerySpecStore.SaveAsync"/>.
    /// </summary>
    /// <param name="caller">The user; the catalogue checks the rights of the role.</param>
    /// <param name="last">The last query of the thread, or null.</param>
    /// <param name="patch">The change.</param>
    /// <param name="period">The days of <see cref="SpecPatch.SetTimeRange"/>; null when the patch has none.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <exception cref="ArgumentException">Only one of time range and <paramref name="period"/> is given.</exception>
    /// <exception cref="InvalidOperationException">
    /// No <see cref="ISpecCatalogue"/> is registered: an unchecked query must not run (BR-CONV-E04-11).
    /// </exception>
    Task<SpecPatchResult> ApplyAsync(
        TenantUserContext caller, LastQuerySpec? last, SpecPatch patch, ResolvedTimeRange? period, CancellationToken ct);
}

/// <summary>Checks a query against the report catalogue. E06 implements it.</summary>
public interface ISpecCatalogue
{
    /// <summary>Checks ids, filters, parameters, period and the rights of the role.</summary>
    /// <returns>
    /// The query in the canonical form of E06, or the error: one of the E06 codes, or <see cref="SpecErrorCodes.NotAllowed"/>.
    /// </returns>
    Task<SpecCheck> CheckAsync(TenantUserContext caller, QuerySpec spec, CancellationToken ct);
}

/// <summary>Either the query or the error.</summary>
public sealed record SpecCheck
{
    private SpecCheck()
    {
    }

    public QuerySpec? Spec { get; private init; }

    public SpecError? Error { get; private init; }

    public static SpecCheck Passed(QuerySpec spec) => new() { Spec = spec };

    public static SpecCheck Failed(SpecError error) => new() { Error = error };
}

/// <summary>Either the changed query or the error for the model.</summary>
public sealed record SpecPatchResult
{
    private SpecPatchResult()
    {
    }

    public PatchedSpec? Patched { get; private init; }

    public SpecError? Error { get; private init; }

    public static SpecPatchResult Succeeded(PatchedSpec patched) => new() { Patched = patched };

    public static SpecPatchResult Failed(SpecError error) => new() { Error = error };
}

/// <param name="Spec">The query to run. It has no result handle yet.</param>
/// <param name="Patch">The change as the model asked for it.</param>
/// <param name="Changes">The differences for <c>specSummary.changed</c> of the interpretation line (BR-CONV-E04-12).</param>
public sealed record PatchedSpec(QuerySpec Spec, SpecPatch Patch, IReadOnlyList<SpecChange> Changes);

/// <summary>A tool error for the model, in the fields of E05 §5.2.</summary>
/// <param name="Code">One of <see cref="SpecErrorCodes"/>, or a code of E06.</param>
/// <param name="Message">Plain English without values of the user.</param>
/// <param name="Path">JSON pointer into the tool input, or null.</param>
/// <param name="ValidOptions">What would have been right, when there is a choice.</param>
public sealed record SpecError(string Code, string Message, string? Path, IReadOnlyList<string> ValidOptions);

public static class SpecErrorCodes
{
    /// <summary>The thread has no last query: the question is a new one.</summary>
    public const string NoPreviousQuery = "NO_PREVIOUS_QUERY";

    /// <summary>The patch is empty, too long, or does not fit the last query.</summary>
    public const string PatchInvalid = "PATCH_INVALID";

    /// <summary>The last query is SQL of the model, which has to write a new one.</summary>
    public const string NotForSql = "REFINE_NOT_SUPPORTED_TIER3";

    /// <summary>The role may not use the report or metric.</summary>
    public const string NotAllowed = "NOT_ALLOWED";
}

/// <summary>The last query of every thread, in versions (E04 §3.4).</summary>
public interface ILastQuerySpecStore
{
    /// <summary>The newest version, or null when no question of the thread has read data.</summary>
    /// <exception cref="NotFoundException">The thread is not one of the caller.</exception>
    Task<LastQuerySpec?> GetLatestAsync(TenantUserContext caller, string threadId, CancellationToken ct);

    /// <summary>Stores a new version. Call it only after the query has run (E04 §3.4 step 6).</summary>
    /// <param name="run">The run that asked.</param>
    /// <param name="spec">The query with its result handle.</param>
    /// <param name="patched">For a follow-up: what <see cref="ISpecPatcher"/> gave; null for a new query.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <exception cref="NotFoundException">The run or its thread is not one of the caller.</exception>
    Task<LastQuerySpec> SaveAsync(RunContext run, QuerySpec spec, PatchedSpec? patched, CancellationToken ct);
}

/// <param name="ThreadId">The thread.</param>
/// <param name="Version">From 1.</param>
/// <param name="RunId">The run that asked.</param>
/// <param name="Spec">The query.</param>
public sealed record LastQuerySpec(string ThreadId, int Version, RunId RunId, QuerySpec Spec);
