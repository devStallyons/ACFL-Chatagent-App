using Colorfly.Agent.Core.Runs.Events;

namespace Colorfly.Agent.Eval.Scoring;

/// <summary>A result in memory, to compare it with another one.</summary>
/// <param name="Columns">The columns.</param>
/// <param name="Rows">
/// One value per column, as <see cref="Core.Results.ResultColumn"/> describes them. Can hold personal data: never write
/// them to a report or a log.
/// </param>
public sealed record ResultTable(IReadOnlyList<ComparedColumn> Columns, IReadOnlyList<object?[]> Rows)
{
    /// <summary>The query had more rows.</summary>
    public bool Truncated { get; init; }
}

public sealed record ComparedColumn(string Name, ColumnType Type)
{
    /// <summary>Personal data: its values are hidden in the report of a difference.</summary>
    public bool Pii { get; init; }
}
