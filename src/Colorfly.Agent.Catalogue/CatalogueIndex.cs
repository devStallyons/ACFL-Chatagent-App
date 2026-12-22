using System.Text;
using Colorfly.Agent.Catalogue.Model;
using Colorfly.Agent.Core.Runs;

namespace Colorfly.Agent.Catalogue;

/// <summary>
/// The list of entries in the prompt (E06 §5.4). It only has what every role may use, because the prompt is the same for
/// everybody (FR-AGT-003); the search finds the rest.
/// </summary>
internal static class CatalogueIndex
{
    /// <summary>3,000 tokens of about 4 characters.</summary>
    public const int MaxLength = 12_000;

    private const int MaxDescription = 110;

    public static string Write(CatalogueContent content, JoinGraph graph)
    {
        var text = new StringBuilder("Reports\n");
        foreach (var report in content.Reports.Values.Where(ForEverybody))
        {
            text.Append(Line(report, report.Description));
        }

        text.Append("Metrics\n");
        foreach (var metric in content.Metrics.Values.Where(ForEverybody))
        {
            text.Append(Line(metric, metric.Description));
        }

        // Most metrics have the same dimensions, so they are listed once for each view.
        text.Append("Dimensions by metric\n");
        var dimensions = content.Dimensions.Values.Where(ForEverybody).ToList();
        foreach (var group in content.Metrics.Values.Where(ForEverybody)
            .GroupBy(metric => string.Join(", ", dimensions.Where(dimension => CatalogueSnapshot.Reaches(content, graph, metric, dimension)).Select(dimension => dimension.Id))))
        {
            text.Append(string.Join(", ", group.Select(metric => metric.Id))).Append(": ").Append(group.Key.Length > 0 ? group.Key : "none").Append('\n');
        }

        return text.ToString().TrimEnd();
    }

    private static bool ForEverybody(CatalogueEntry entry) => entry.Status == EntryStatus.Active && PortalRoles.All.All(entry.AllowedFor);

    private static string Line(CatalogueEntry entry, LocalText description)
    {
        var sentence = description.En.Split(". ")[0].TrimEnd('.');
        return $"{entry.Id} · {entry.Title.En} · {(sentence.Length <= MaxDescription ? sentence : sentence[..(MaxDescription - 1)] + "…")}\n";
    }
}
