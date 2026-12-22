using System.Collections.Frozen;
using System.Security.Cryptography;
using System.Text;
using Colorfly.Agent.Infrastructure.Hosting;
using Colorfly.Agent.SqlGuard;

namespace Colorfly.Agent.Infrastructure.Queries;

/// <summary>Reads the policy of the SQL guard from <c>guard/</c> at the first use.</summary>
internal sealed class GuardPolicyFiles : IGuardPolicySource
{
    private const string FunctionsFile = "guard/sql-functions.yaml";

    private const string PolicyFile = "guard/policy.yaml";

    private readonly Lazy<GuardPolicy> policy;

    public GuardPolicyFiles(DataFolder files) => policy = new(() => Load(files));

    public GuardPolicy Policy => policy.Value;

    private static GuardPolicy Load(DataFolder files)
    {
        var functions = files.ReadYaml<Functions>(FunctionsFile);
        var limits = files.ReadYaml<PolicyEntry>(PolicyFile).Limits;
        var allowed = ToSet(functions.Allowed.Values.SelectMany(group => group));
        var environment = ToSet(functions.Environment);
        var unsupported = ToSet(functions.Unsupported);
        if (allowed.Count == 0 || allowed.Overlaps(environment) || allowed.Overlaps(unsupported))
        {
            throw DataFolder.Problem(FunctionsFile, "it allows no function, or one that it also rejects");
        }

        if (new[] { limits.Characters, limits.Nodes, limits.Depth, limits.Joins, limits.ListItems, limits.CommonTableExpressions }.Any(limit => limit <= 0))
        {
            throw DataFolder.Problem(PolicyFile, "every limit must be above 0");
        }

        return new(
            Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(files.Read(FunctionsFile) + files.Read(PolicyFile)))),
            new(limits.Characters, limits.Nodes, limits.Depth, limits.Joins, limits.ListItems, limits.CommonTableExpressions),
            allowed, environment, unsupported);
    }

    private static FrozenSet<string> ToSet(IEnumerable<string> names) => names.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private sealed class Functions
    {
        public Dictionary<string, List<string>> Allowed { get; set; } = [];

        public List<string> Environment { get; set; } = [];

        public List<string> Unsupported { get; set; } = [];
    }

    private sealed class PolicyEntry
    {
        public Limits Limits { get; set; } = new();
    }

    private sealed class Limits
    {
        public int Characters { get; set; }

        public int Nodes { get; set; }

        public int Depth { get; set; }

        public int Joins { get; set; }

        public int ListItems { get; set; }

        public int CommonTableExpressions { get; set; }
    }
}
