using System.Text.RegularExpressions;
using Colorfly.Agent.Core.Runs;

namespace Colorfly.Agent.Api.Chat;

/// <summary>User, role and client of a request as the app asserts them (BR-API-E03-04).</summary>
internal static partial class UserHeaders
{
    public const string User = "X-Colorfly-User";
    public const string Role = "X-Colorfly-Role";
    public const string Client = "X-Colorfly-Client";

    public static bool IsClient(string value) => ClientPattern().IsMatch(value);

    /// <summary>Checks all three, so that a developer sees every mistake at once.</summary>
    public static IReadOnlyList<FieldIssue> Read(IHeaderDictionary headers, out string user, out string role, out string client)
    {
        var issues = new List<FieldIssue>();
        user = Take(User, value => UserPattern().IsMatch(value), "must be 1 to 64 characters of A-Z a-z 0-9 . _ : / -");
        role = Take(Role, PortalRoles.IsKnown, "unknown role");
        client = Take(Client, IsClient, "must be android, ios or web, a slash and the app version");
        return issues;

        string Take(string name, Func<string, bool> isValid, string issue)
        {
            var values = headers[name];
            // A header that is sent empty is there, with a value that is not valid (TC-API-061).
            if (values.Count == 0)
            {
                issues.Add(new(name, "is required"));
                return string.Empty;
            }

            if (values is not [{ } value] || !isValid(value))
            {
                issues.Add(new(name, issue));
                return string.Empty;
            }

            return value;
        }
    }

    [GeneratedRegex(@"^[A-Za-z0-9._:/-]{1,64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex UserPattern();

    [GeneratedRegex(@"^(android|ios|web)/[0-9A-Za-z.+-]{1,32}\z", RegexOptions.CultureInvariant)]
    private static partial Regex ClientPattern();
}
