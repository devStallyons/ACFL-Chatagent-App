using Colorfly.Agent.Core.Conversations;

namespace Colorfly.Agent.Core.Answers;

/// <summary>
/// What <c>explain_last_answer</c> found about the last answer of a thread (E08 UC-ANS-04, DR-0121): the stored query, its
/// stored result and what the catalogue says about it. Nothing comes from words of the model, and no query runs.
/// </summary>
/// <param name="Spec">The last query of the thread; null when the thread has no data answer (3a).</param>
/// <param name="Answer">The stored answer, for the interpretation line; null when its result is gone.</param>
/// <param name="Source">The catalogue entries behind it; null for SQL of the model.</param>
public sealed record Explanation(QuerySpec? Spec, DataAnswer? Answer, AnswerSource? Source)
{
    /// <summary>The thread has no earlier data answer.</summary>
    public static Explanation None { get; } = new(null, null, null);
}

/// <summary>The catalogue entries behind an answer of Tier 1 or 2, in the language of the answer.</summary>
/// <param name="Title">Title of the report, or the metrics joined.</param>
/// <param name="Backing">For a report: the label of the object it reads, never its SQL.</param>
/// <param name="Measures">For metrics: each with its catalogue definition.</param>
/// <param name="Dimensions">Labels of the dimensions.</param>
/// <param name="Filters">Filters as the user may read them; personal data is masked.</param>
public sealed record AnswerSource(
    string Title, string? Backing, IReadOnlyList<MeasureDefinition> Measures, IReadOnlyList<string> Dimensions, IReadOnlyList<string> Filters);

/// <param name="Name">Label of the metric.</param>
/// <param name="Description">Its description in the catalogue.</param>
/// <param name="Unit">The unit it is shown in, for example <c>₹ lakh</c>; null without one.</param>
public sealed record MeasureDefinition(string Name, string Description, string? Unit);

/// <summary>Writes the texts of an explanation (E08 §3.3 steps 5-6). A pure function.</summary>
public static class ExplanationWriter
{
    /// <summary>The executed SQL starts with this line, in every language.</summary>
    public const string SqlHead = "SQL:\n";

    /// <param name="explanation">What the tool found.</param>
    /// <param name="texts">Fixed texts in the language of the answer.</param>
    /// <param name="showSql">Whether the role may see the SQL of a Tier 3 answer (<see cref="SqlDisplay.MayShow"/>).</param>
    /// <returns>The text, and the second text with the SQL or null.</returns>
    public static (string Text, string? Sql) Write(Explanation explanation, NoticeTexts texts, bool showSql)
    {
        ArgumentNullException.ThrowIfNull(explanation);
        ArgumentNullException.ThrowIfNull(texts);
        if (explanation.Spec is not { } spec)
        {
            return (texts.Get("explain_none"), null);
        }

        var source = explanation.Source;
        var lines = new List<string>();
        switch (spec.Tier)
        {
            case 1:
                lines.Add(texts.Fill("explain_report", ("title", source?.Title ?? spec.ReportId ?? ""), ("source", source?.Backing ?? spec.ReportId ?? "")));
                break;
            case 2:
                lines.Add(texts.Get("explain_metrics"));
                lines.AddRange((source?.Measures ?? []).Select(measure => measure.Unit is { Length: > 0 } unit
                    ? texts.Fill("explain_metric_unit", ("name", measure.Name), ("description", Sentence(measure.Description)), ("unit", unit))
                    : texts.Fill("explain_metric", ("name", measure.Name), ("description", Sentence(measure.Description)))));
                break;
            default:
                lines.Add(texts.Fill("explain_sql", ("purpose", spec.Purpose ?? "")));
                break;
        }

        if (spec.Tier != 3 && source is not null)
        {
            if (source.Dimensions.Count > 0)
            {
                lines.Add(texts.Fill("explain_grouping", ("dims", string.Join(", ", source.Dimensions))));
            }

            if (source.Filters.Count > 0)
            {
                lines.Add(texts.Fill("explain_filters", ("filters", string.Join("; ", source.Filters))));
            }
        }

        var sql = spec.Tier == 3 && showSql && spec.Sql is { Length: > 0 } text ? SqlHead + text.Trim() : null;
        if (spec.Tier == 3 && sql is null)
        {
            lines.Add(texts.Get("sql_hidden"));
        }

        return (string.Join("\n", lines), sql);
    }

    /// <summary>A description without its full stop, so that the template can put the unit behind it.</summary>
    private static string Sentence(string description) => description.Trim().TrimEnd('.', '।').Trim();
}

/// <summary>Who may read the SQL of a Tier 3 answer (FR-ANS-007, tenant setting <c>showSqlToRoles</c>, DR-0233).</summary>
public static class SqlDisplay
{
    public static bool MayShow(Runs.TenantUserContext caller)
    {
        ArgumentNullException.ThrowIfNull(caller);
        return caller.Tenant.Settings.ShowSqlToRoles.Contains(caller.Role, StringComparer.Ordinal);
    }
}
