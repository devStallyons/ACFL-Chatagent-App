using System.Text.RegularExpressions;

namespace Colorfly.Agent.Core.Tenancy;

/// <summary>The format of a USER_CODE or DealerCode, as the header <c>X-Colorfly-User</c> carries it (E03 BR-API-E03-04).</summary>
public static partial class UserCodes
{
    public static bool IsValid(string code) => Format().IsMatch(code);

    [GeneratedRegex(@"\A[A-Za-z0-9._:/-]{1,64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Format();
}
