namespace Colorfly.Agent.Core.Answers;

/// <summary>Settings <c>Answer</c> (E08 §7).</summary>
public sealed class AnswerOptions
{
    public const string Section = "Answer";

    /// <summary>Rows in the table event; the rest stays in the stored result.</summary>
    public int InlineRowLimit { get; set; } = 200;

    /// <summary>Longer texts of the model are cut behind a sentence.</summary>
    public int NarrativeMaxChars { get; set; } = 1_500;

    public ChartOptions Charts { get; set; } = new();

    /// <summary>The first setting that is out of range, as a message that names it, or null.</summary>
    public string? FindProblem() =>
        Range("InlineRowLimit", InlineRowLimit, 50, 200) // the schema of the event ends at 200
        ?? Range("NarrativeMaxChars", NarrativeMaxChars, 500, 4_000)
        ?? Range("Charts:MaxSeries", Charts.MaxSeries, 1, 12)
        ?? Range("Charts:MaxPoints", Charts.MaxPoints, 50, 500)
        ?? Range("Charts:MaxCategories", Charts.MaxCategories, 5, 30)
        ?? Range("Charts:MaxSlices", Charts.MaxSlices, 3, 12)
        ?? Range("Charts:MaxStacks", Charts.MaxStacks, 2, 12)
        ?? Range("Charts:PngRenderTimeoutMs", Charts.PngRenderTimeoutMs, 1_000, 15_000);

    private static string? Range(string name, int value, int min, int max) =>
        value >= min && value <= max ? null : $"{Section}:{name} must be between {min} and {max}.";
}

/// <summary>Limits of a chart, so that it can be read on a phone (BR-ANS-E08-14, 15).</summary>
public sealed class ChartOptions
{
    public bool Enabled { get; set; } = true;

    public int MaxSeries { get; set; } = 12;

    /// <summary>Categories times series.</summary>
    public int MaxPoints { get; set; } = 500;

    /// <summary>For bars and stacked bars.</summary>
    public int MaxCategories { get; set; } = 15;

    /// <summary>For a pie.</summary>
    public int MaxSlices { get; set; } = 8;

    /// <summary>Parts of one stacked bar.</summary>
    public int MaxStacks { get; set; } = 8;

    /// <summary>The picture of a chart (E08 §3.1 step 9b): after this the chart is sent without it, with <c>pngUrl</c> null.</summary>
    public int PngRenderTimeoutMs { get; set; } = 5_000;
}
