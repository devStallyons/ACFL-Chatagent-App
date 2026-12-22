using Colorfly.Agent.Core.Conversations;
using Colorfly.Agent.Core.Results;
using Colorfly.Agent.Core.Runs.Events;

namespace Colorfly.Agent.Core.AgentLoop;

/// <summary>
/// The list of a ranking follows the order of the result (system prompt, "How the text looks"). Haiku once left the fourth
/// dealer of a top 5 out of the list and named it after the fifth (sty_bsb monkey run 2026-12-18, A23). Only lines that
/// start with "• " and name a row of the result count; a row that the text does not name at all may be left out.
/// </summary>
internal static class RankingCheck
{
    private const string Bullet = "• ";

    /// <summary>The rows that the list puts out of order, or leaves out while the text names them elsewhere.</summary>
    public static IReadOnlyList<string> FindMisplaced(string text, QuerySpec spec, ModelResultView view)
    {
        if (spec.Sort.Count == 0 || view.SampleRows.Count < 2)
        {
            return [];
        }

        var texts = view.Columns.Select((column, index) => (column, index)).Where(each => each.column.Type == ColumnType.Text && !each.column.Pii)
            .Select(each => each.index).ToArray();
        var names = view.SampleRows.Select(row => texts.Select(index => (row[index] as string)?.Trim()).OfType<string>()
            .Where(name => name.Length > 0 && name != ModelResultView.MaskedValue).ToArray()).ToArray();

        var listed = new List<int>();
        var outside = new List<string>();
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (!line.StartsWith(Bullet, StringComparison.Ordinal))
            {
                outside.Add(line);
                continue;
            }

            var body = line[Bullet.Length..];
            var colon = body.IndexOf(':', StringComparison.Ordinal);
            var name = (colon >= 0 ? body[..colon] : body).Trim();
            var row = Array.FindIndex(names, each => each.Any(value => string.Equals(value, name, StringComparison.OrdinalIgnoreCase)));
            if (row >= 0)
            {
                listed.Add(row);
            }
        }

        if (listed.Count < 2)
        {
            return [];
        }

        var misplaced = new List<string>();
        for (var i = 1; i < listed.Count; i++)
        {
            if (listed[i] <= listed[i - 1])
            {
                misplaced.Add(names[listed[i]][0]);
            }
        }

        var rest = string.Join('\n', outside);
        for (var row = 0; row < listed.Max(); row++)
        {
            if (!listed.Contains(row) && names[row].FirstOrDefault(name => rest.Contains(name, StringComparison.OrdinalIgnoreCase)) is { } named)
            {
                misplaced.Add(named);
            }
        }

        return [.. misplaced.Distinct(StringComparer.Ordinal)];
    }
}
