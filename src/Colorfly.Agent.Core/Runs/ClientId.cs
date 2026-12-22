using System.Text.RegularExpressions;

namespace Colorfly.Agent.Core.Runs;

/// <summary>Format of the ids a client chooses: thread, run and message (BR-API-E03-06).</summary>
public static partial class ClientId
{
    public static bool IsValid(ReadOnlySpan<char> value) => Pattern().IsMatch(value);

    [GeneratedRegex(@"^[A-Za-z0-9_-]{8,64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Pattern();
}
