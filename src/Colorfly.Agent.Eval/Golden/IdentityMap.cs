using System.Text.Json.Nodes;
using Colorfly.Agent.Catalogue.Loading;

namespace Colorfly.Agent.Eval.Golden;

/// <summary>
/// Which user of the snapshot a <c>userRef</c> stands for (BR-ADM-E14-22). The questions are in git and must not name real
/// users, so the map is a file beside them that git ignores: <c>eval/identities.&lt;snapshotId&gt;.yaml</c>.
/// </summary>
public sealed class IdentityMap(IReadOnlyDictionary<string, EvalIdentity> identities)
{
    public static string FileNameOf(string snapshotId) => $"identities.{snapshotId}.yaml";

    /// <exception cref="KeyNotFoundException">The map has no such reference: check the questions with <see cref="Check"/> first.</exception>
    public EvalIdentity this[string userRef] => identities[userRef];

    /// <param name="file">Path of the file.</param>
    /// <param name="snapshotId">The snapshot it must be for.</param>
    public static (IdentityMap? Map, IReadOnlyList<GoldenIssue> Issues) Read(string file, string snapshotId)
    {
        ArgumentException.ThrowIfNullOrEmpty(file);
        var name = Path.GetFileName(file);
        var issues = new List<GoldenIssue>();
        JsonNode? root;
        try
        {
            root = YamlJson.Read(File.ReadAllText(file));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (null, [new(name, "cannot be read")]);
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException)
        {
            return (null, [new(name, "is not valid YAML, or has a reference twice")]);
        }

        if (root is not JsonObject map)
        {
            return (null, [new(name, "must be a mapping")]);
        }

        var fields = new YamlFields(map, name, issues);
        if (fields.Text("snapshotId", required: true) is { } snapshot && snapshot != snapshotId)
        {
            fields.Add("snapshotId", $"is {snapshot}, but the set is for {snapshotId}");
        }

        var identities = new Dictionary<string, EvalIdentity>(StringComparer.Ordinal);
        if (fields.Node("identities") is JsonObject entries)
        {
            foreach (var (userRef, value) in entries)
            {
                if (value is not JsonObject entry)
                {
                    issues.Add(new(name, $"{userRef} must have userCode and role"));
                    continue;
                }

                var identity = new YamlFields(entry, $"{name}, {userRef}", issues);
                var code = identity.Text("userCode", required: true, max: 64);
                var role = identity.OneOf("role", Core.Runs.PortalRoles.All.ToList(), required: true);
                identity.Done();
                if (code is not null && role is not null)
                {
                    identities[userRef] = new(code, role);
                }
            }
        }
        else
        {
            fields.Add("identities", "is missing");
        }

        fields.Done();
        return issues.Count > 0 ? (null, issues) : (new(identities), issues);
    }

    /// <summary>The questions whose reference is missing or belongs to another role.</summary>
    public IReadOnlyList<GoldenIssue> Check(IEnumerable<GoldenQuestion> questions)
    {
        ArgumentNullException.ThrowIfNull(questions);
        var issues = new List<GoldenIssue>();
        foreach (var question in questions)
        {
            if (!identities.TryGetValue(question.UserRef, out var identity))
            {
                issues.Add(new(question.Id, $"userRef {question.UserRef} is not in the identity map"));
            }
            else if (identity.Role != question.Role)
            {
                issues.Add(new(question.Id, $"role is {question.Role}, but userRef {question.UserRef} has the role {identity.Role}"));
            }
        }

        return issues;
    }
}

/// <param name="UserCode">As the app would send it.</param>
/// <param name="Role">Portal role.</param>
public sealed record EvalIdentity(string UserCode, string Role);
