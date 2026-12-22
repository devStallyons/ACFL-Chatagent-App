using System.Text.RegularExpressions;

namespace Colorfly.TestClient.Relay;

/// <summary>The values the agent accepts in the user headers (BR-API-E03-04, BR-API-E03-26).</summary>
internal static partial class IdentityRules
{
    public static readonly IReadOnlyList<string> ClientTypes = ["android", "ios", "web"];

    private static readonly HashSet<string> Roles = new(StringComparer.Ordinal)
    {
        "ADMIN", "SH", "BM", "ZM", "ZSM", "ASM", "ABM", "SO", "TSE", "MDD", "SMD", "DEALER",
    };

    public static bool IsRole(string? value) => value is not null && Roles.Contains(value);

    public static bool IsClientType(string? value) => value is not null && ClientTypes.Contains(value, StringComparer.Ordinal);

    public static bool IsUserCode(string? value) => value is not null && UserCodePattern().IsMatch(value);

    [GeneratedRegex(@"\A[A-Za-z0-9._:/-]{1,64}\z")]
    private static partial Regex UserCodePattern();
}
