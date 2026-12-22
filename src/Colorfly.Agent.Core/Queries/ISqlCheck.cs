using System.Text.Json.Nodes;

namespace Colorfly.Agent.Core.Queries;

/// <summary>Checks SQL that our own compiler wrote with the guard profile <c>compiled</c> (E07 §5.1). A hit is a defect of ours.</summary>
public interface ICompiledSqlCheck
{
    /// <param name="sql">The statement.</param>
    /// <param name="parameters">Names of the parameters it may use, with <c>@</c>.</param>
    /// <returns>Rule codes of the violations; empty when the statement is accepted.</returns>
    IReadOnlyList<string> Check(string sql, IReadOnlyCollection<string> parameters);
}

/// <summary>Makes <c>tier3Context</c> of <c>search_catalogue</c>: the views, examples and rules the model may write SQL with (E07 §3.3).</summary>
public interface ITier3ContextBuilder
{
    /// <param name="question">The search text.</param>
    /// <param name="hits">Ids and titles of the best catalogue entries, to find related views.</param>
    JsonObject Build(string question, IReadOnlyList<string> hits);
}
