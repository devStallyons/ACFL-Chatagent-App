using Colorfly.Agent.Catalogue.Model;
using Colorfly.Agent.Core.Conversations;
using Colorfly.Agent.Core.Language;
using Colorfly.Agent.Core.Runs.Events;

namespace Colorfly.Agent.Catalogue.Running;

/// <summary>Says which KPI a query shows, and whether the user or the role chose it (BR-CAT-E06-17).</summary>
internal static class KpiNames
{
    private const char Separator = '+';

    /// <summary>The default of the role, when the question leaves the KPI open and the query shows just that.</summary>
    public static KpiDefault? DefaultFor(QuerySpec spec, CatalogueView view, string question)
    {
        var kpis = KpisOf(spec, view);
        var defaults = view.Snapshot.Content.Intents.RoleDefaults.GetValueOrDefault(view.Role);
        return defaults is not null && kpis.Count > 0 && kpis.All(defaults.Contains) && view.Snapshot.Index.Words.LeavesKpiOpen(question)
            ? new(string.Join(Separator, defaults.Where(kpis.Contains)), KpiReason.RoleDefault) // the main one of the role first
            : null;
    }

    public static KpiChoice? ChoiceOf(QuerySpec spec, CatalogueView view, ReplyLanguage language)
    {
        IReadOnlyList<string> kpis = spec.KpiDefault is { } assumed ? assumed.Kpi.Split(Separator) : KpisOf(spec, view);
        return kpis.Count == 0
            ? null
            : new(string.Join(Separator, kpis), LabelOf(kpis, view.Snapshot.Content, language), spec.KpiDefault?.Reason ?? KpiReason.Named);
    }

    public static string LabelOf(IEnumerable<string> kpis, CatalogueContent content, ReplyLanguage language) =>
        string.Join(And(language), kpis.Select(kpi => content.Intents.Kpis[kpi].Label.In(language)));

    public static string And(ReplyLanguage language) => language == ReplyLanguage.Hindi ? " और " : " and ";

    private static List<string> KpisOf(QuerySpec spec, CatalogueView view)
    {
        var kpis = spec.Kind == SpecKind.Report ? [view.Report(spec.ReportId!)?.Kpi] : spec.Metrics.Select(id => view.Metric(id)?.Kpi);
        return [.. kpis.OfType<string>().Distinct(StringComparer.Ordinal)];
    }
}
