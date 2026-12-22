namespace Colorfly.Agent.Core.Answers;

/// <summary>Sentences of code about figures that are not there (FR-ANS-006, FR-ANS-011).</summary>
internal static class EmptyTexts
{
    /// <summary>Instead of a table: which data is not loaded, or what nothing was found for.</summary>
    public static string Of(DataAnswer answer, NoticeTexts texts)
    {
        if (answer.IsNotLoaded)
        {
            // With the newest day that has data, so that the user knows which period to ask for instead.
            return string.Join(' ', answer.NotLoaded.DistinctBy(missing => missing.Dataset)
                .SelectMany(missing => new[] { texts.NotLoaded(missing), texts.NewestData(missing) })
                .Where(sentence => sentence.Length > 0));
        }

        var what = answer.Labels.Filters.Select(InterpretationBuilder.FilterText);
        if (answer.ShownPeriod is { } period)
        {
            what = what.Prepend(texts.Period(period.From, period.To));
        }

        var text = string.Join(", ", what);
        return text.Length == 0 ? texts.Get("empty_plain") : texts.Fill("empty", ("what", text));
    }

    /// <summary>A missing target is a job for somebody, so it is also said in the text (BR-ANS-E08-47).</summary>
    public static string WithMissingTarget(string narrative, DataAnswer answer, NoticeTexts texts) =>
        answer.Spec.TimeRange is { } period && period.From.Year == period.To.Year && period.From.Month == period.To.Month
            && answer.ZeroBase.Any(zero => zero.Reason == "no_target" && zero.Rows.Count == answer.View.RowCount)
            ? $"{narrative}\n{texts.Fill("no_target_text", ("month", IndianFormatter.Month(period.From)))}"
            : narrative;
}
