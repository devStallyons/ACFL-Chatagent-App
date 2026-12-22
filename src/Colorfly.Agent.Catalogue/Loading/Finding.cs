namespace Colorfly.Agent.Catalogue.Loading;

public enum FindingLevel
{
    Error,
    Warning,
}

/// <summary>One problem in the catalogue files.</summary>
/// <param name="Level">An error keeps the catalogue from being used.</param>
/// <param name="Entry">Id of the entry, or the file name for the files without ids.</param>
/// <param name="Path">Field, like <c>output[3]</c>; empty for the whole entry.</param>
/// <param name="Message">What is wrong.</param>
public sealed record Finding(FindingLevel Level, string Entry, string Path, string Message)
{
    /// <summary>The line of <c>catalogue validate</c>.</summary>
    public override string ToString() =>
        string.Join(' ', new[] { Level == FindingLevel.Error ? "ERROR" : "WARN", Entry, Path, Message }.Where(part => part.Length > 0));
}
