namespace Colorfly.Agent.SqlGuard;

/// <summary>What the guard found. Exactly one of the three: an accepted statement, a syntax error or violations.</summary>
public sealed record GuardResult
{
    /// <summary>The accepted statement, written anew from the syntax tree. The text of the model never reaches the server.</summary>
    public GuardedSql? Accepted { get; private init; }

    public SyntaxProblem? SyntaxError { get; private init; }

    public IReadOnlyList<GuardViolation> Violations { get; private init; } = [];

    public GuardMetrics Metrics { get; private init; } = new(0, 0, 0, 0, 0);

    internal static GuardResult Accept(GuardedSql sql, GuardMetrics metrics) => new() { Accepted = sql, Metrics = metrics };

    internal static GuardResult Reject(SyntaxProblem problem) => new() { SyntaxError = problem };

    internal static GuardResult Reject(IReadOnlyList<GuardViolation> violations, GuardMetrics? metrics = null) =>
        new() { Violations = violations, Metrics = metrics ?? new(0, 0, 0, 0, 0) };
}

/// <param name="Rule">Code from <see cref="SqlRules"/>, some with a detail after a colon.</param>
/// <param name="Line">From 1.</param>
/// <param name="Column">From 1.</param>
/// <param name="Near">The text there, at most 60 characters.</param>
public sealed record GuardViolation(string Rule, int Line, int Column, string Near);

public sealed record SyntaxProblem(int Line, int Column, string Message);

/// <param name="Nodes">Nodes of the syntax tree.</param>
/// <param name="Depth">Deepest nesting of queries.</param>
/// <param name="Joins">All joins of the statement.</param>
/// <param name="LongestList">Values in the longest IN list.</param>
/// <param name="CommonTableExpressions">Their number.</param>
public sealed record GuardMetrics(int Nodes, int Depth, int Joins, int LongestList, int CommonTableExpressions);

/// <summary>SQL that the guard has accepted. Only the guard makes one. It has neither row cap nor row scope yet.</summary>
public sealed class GuardedSql
{
    internal GuardedSql(string text, IReadOnlyList<string> views, bool readsPersonalData)
    {
        Text = text;
        Views = views;
        ReadsPersonalData = readsPersonalData;
    }

    public string Text { get; }

    /// <summary>Names of the views it reads, with schema, each once.</summary>
    public IReadOnlyList<string> Views { get; }

    /// <summary>True when it names a column with personal data, or takes all columns of a view that has one.</summary>
    public bool ReadsPersonalData { get; }
}
