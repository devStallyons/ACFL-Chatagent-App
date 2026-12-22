using System.Diagnostics;

namespace Colorfly.Agent.Core.AgentLoop;

/// <summary>Spans of the agent core (E05 §8.3). They have names, times and counts, never a text of the conversation.</summary>
public static class AgentTelemetry
{
    /// <summary>The API exports this source.</summary>
    public const string SourceName = "Colorfly.Agent";

    public static ActivitySource Source { get; } = new(SourceName);
}
