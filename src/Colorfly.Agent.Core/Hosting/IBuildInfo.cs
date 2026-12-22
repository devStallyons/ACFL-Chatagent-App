namespace Colorfly.Agent.Core.Hosting;

/// <summary>Which build this process runs (E01 §5.5).</summary>
public interface IBuildInfo
{
    /// <summary>Semantic version without build metadata.</summary>
    string Version { get; }

    /// <summary>Git commit, 40 lower-case hex digits; all zeros when the build did not record one.</summary>
    string BuildSha { get; }

    DateTimeOffset BuildTimeUtc { get; }
}
