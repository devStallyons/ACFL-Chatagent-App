namespace Colorfly.Agent.Catalogue.Model;

/// <summary>How a view gets to the column of a dimension.</summary>
/// <param name="Joins">From the view to the one with the column; empty when the view has it itself.</param>
/// <param name="Column">The column.</param>
internal sealed record ColumnPath(IReadOnlyList<JoinEntry> Joins, string Column);

/// <summary>The shortest way from one view to another (BR-CAT-E06-06).</summary>
internal sealed class JoinGraph(IReadOnlyList<JoinEntry> joins)
{
    public const int MaxHops = 3;

    private readonly ILookup<string, JoinEntry> from = joins.ToLookup(join => join.From, StringComparer.OrdinalIgnoreCase);

    /// <summary>Null when the dimension cannot be reached.</summary>
    public ColumnPath? PathTo(DimensionEntry dimension, string view)
    {
        if (string.Equals(dimension.View, view, StringComparison.OrdinalIgnoreCase))
        {
            return new([], dimension.Column);
        }

        if (dimension.AlsoOn.FirstOrDefault(other => string.Equals(other.View, view, StringComparison.OrdinalIgnoreCase)) is { } here)
        {
            return new([], here.Column);
        }

        return JoinsTo(dimension.View, view) is { } path ? new(path, dimension.Column) : null;
    }

    /// <summary>A view that can be reached from itself, or null.</summary>
    public string? FindCycle() => from.Select(group => group.Key).FirstOrDefault(view => Paths(view, int.MaxValue).Any(path => Same(path[^1].To, view)));

    private IReadOnlyList<JoinEntry>? JoinsTo(string target, string start) =>
        Paths(start, MaxHops).FirstOrDefault(path => Same(path[^1].To, target));

    /// <summary>The shortest path to every view that can be reached, the nearest first.</summary>
    private IEnumerable<IReadOnlyList<JoinEntry>> Paths(string start, int maxHops)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var open = new Queue<IReadOnlyList<JoinEntry>>(from[start].Select(join => (IReadOnlyList<JoinEntry>)[join]));
        while (open.TryDequeue(out var path))
        {
            if (!seen.Add(path[^1].To))
            {
                continue;
            }

            yield return path;
            foreach (var next in path.Count < maxHops ? from[path[^1].To] : [])
            {
                open.Enqueue([.. path, next]);
            }
        }
    }

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
