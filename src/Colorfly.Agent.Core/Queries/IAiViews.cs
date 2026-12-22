using Colorfly.Agent.Core.Scope;

namespace Colorfly.Agent.Core.Queries;

/// <summary>The views of schema <c>ai</c>, from <c>catalogue/schema/ai-views.yaml</c>. Nothing else of a tenant database may be read.</summary>
public interface IAiViews
{
    IReadOnlyList<AiView> All { get; }

    /// <param name="name">With schema, for example <c>ai.v_kpi_daily</c>; case does not matter.</param>
    AiView? Find(string name);
}

/// <param name="Name">With schema.</param>
/// <param name="Description">Plain English, for the model.</param>
/// <param name="Columns">All columns.</param>
/// <param name="Scope">Columns with the row scope. Empty and not <paramref name="ScopeNeutral"/>: only code of ours may read it.</param>
/// <param name="ScopeNeutral">Has no rows of a dealer or user, for example the model list.</param>
/// <param name="Joins">Views it can be joined with.</param>
public sealed record AiView(
    string Name, string Description, IReadOnlyList<AiColumn> Columns, IReadOnlyList<ScopeColumn> Scope, bool ScopeNeutral,
    IReadOnlyList<AiJoin> Joins)
{
    /// <summary>
    /// Its own SQL has no join that only a loop can do (no cross join, no apply), so a query of such views may forbid loop
    /// joins (<c>no_loop_joins</c> in the file).
    /// </summary>
    public bool NoLoopJoins { get; init; }
}

/// <param name="Name">Column name.</param>
/// <param name="SqlType">For example <c>date</c>.</param>
/// <param name="Description">Plain English.</param>
/// <param name="Pii">Kind of personal data, or <c>none</c>.</param>
public sealed record AiColumn(string Name, string SqlType, string Description, string Pii);

/// <param name="Column">Column name.</param>
/// <param name="Key">What its codes stand for.</param>
public sealed record ScopeColumn(string Column, ScopeKey Key);

/// <param name="View">The other view, with schema.</param>
/// <param name="On">Pairs of columns: here and there.</param>
public sealed record AiJoin(string View, IReadOnlyList<KeyValuePair<string, string>> On);
