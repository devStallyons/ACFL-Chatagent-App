using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Colorfly.TestClient.Relay;

/// <summary>Pure rules of the sign-in against <c>TBL_USER_MAS</c>.</summary>
internal static partial class LoginRules
{
    /// <summary>
    /// Portal <c>USER_ROLE</c> to agent role. The employee roles are the role mapping list of <c>ai.user_scope</c>
    /// (docker/sqlserver/ai/ai_user_scope.sql); keep both lists the same. MDD, SMD and DEALER accounts get their scope
    /// in that view from TBL_DEALER_MAPPING by their own code. Administrator becomes ADMIN, which the agent accepts
    /// only for user codes on its own allow-list.
    /// </summary>
    private static readonly Dictionary<string, string> RoleMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["SH"] = "SH",
        ["BM"] = "BM",
        ["ZM"] = "ZM",
        ["ZSM"] = "ZSM",
        ["ASM"] = "ASM",
        ["ABM"] = "ABM",
        ["SO"] = "SO",
        ["TSE"] = "TSE",
        ["MDD"] = "MDD",
        ["SMD"] = "SMD",
        ["DEALER"] = "DEALER",
        ["Administrator"] = "ADMIN",
    };

    public static string? AgentRole(string? portalRole) =>
        portalRole is not null && RoleMap.TryGetValue(portalRole.Trim(), out var role) ? role : null;

    /// <summary>
    /// The portal keeps passwords as plain text. They are compared here, ordinal and in fixed time, never in SQL:
    /// the database collation ignores case and trailing blanks. A blank stored password never matches.
    /// </summary>
    public static bool PasswordMatches(string? stored, string given)
    {
        if (string.IsNullOrWhiteSpace(stored))
        {
            // Same work as a real comparison, so the answer time does not tell which case it was.
            CryptographicOperations.FixedTimeEquals(Hash(given), Hash(given + "\0"));
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(Hash(stored), Hash(given));
    }

    /// <summary>The trimmed address, or null when it cannot be an email address.</summary>
    public static string? NormalizeEmail(string? email)
    {
        var trimmed = email?.Trim();
        return trimmed is { Length: > 0 and <= 254 } && EmailPattern().IsMatch(trimmed) ? trimmed : null;
    }

    /// <summary>Hashing first gives both sides the same length, so the comparison time does not depend on it.</summary>
    private static byte[] Hash(string value) => SHA256.HashData(Encoding.UTF8.GetBytes(value));

    [GeneratedRegex(@"\A[^\s@]+@[^\s@]+\.[^\s@]+\z")]
    private static partial Regex EmailPattern();
}
