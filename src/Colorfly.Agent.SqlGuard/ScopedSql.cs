using Colorfly.Agent.Core.Scope;

namespace Colorfly.Agent.SqlGuard;

/// <summary>SQL with row cap and row scope, ready to run.</summary>
public sealed class ScopedSql
{
    internal ScopedSql(string text, IReadOnlyList<ScopeKey> keys, int filteredTables)
    {
        Text = text;
        Keys = keys;
        FilteredTables = filteredTables;
    }

    public string Text { get; }

    /// <summary>The scope parameters the text uses. Empty for a scope of all rows and for views without a scope.</summary>
    public IReadOnlyList<ScopeKey> Keys { get; }

    /// <summary>How many table references got the filter.</summary>
    public int FilteredTables { get; }
}
