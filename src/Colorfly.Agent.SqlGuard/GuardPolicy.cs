using System.Collections.Frozen;

namespace Colorfly.Agent.SqlGuard;

/// <summary>What the guard allows, from the files in <c>guard/</c>. Everything that is not allowed here is rejected.</summary>
/// <param name="Version">Hash of the files, for the execution log.</param>
/// <param name="Limits">Size limits.</param>
/// <param name="Functions">Function names that may be called.</param>
/// <param name="EnvironmentFunctions">Not allowed, with advice on dates: current time, random values, server and user.</param>
/// <param name="UnsupportedFunctions">Not allowed: full text, JSON and XML.</param>
/// <remarks>The sets must ignore case.</remarks>
public sealed record GuardPolicy(
    string Version, GuardLimits Limits, FrozenSet<string> Functions, FrozenSet<string> EnvironmentFunctions,
    FrozenSet<string> UnsupportedFunctions);

/// <summary>Size limits of one statement [DR-0118].</summary>
public sealed record GuardLimits(int Characters, int Nodes, int Depth, int Joins, int ListItems, int CommonTableExpressions);

/// <summary>Gives the policy when the guard needs it, so that the files are not read before the first use.</summary>
public interface IGuardPolicySource
{
    GuardPolicy Policy { get; }
}

public enum GuardProfile
{
    /// <summary>SQL of the model.</summary>
    Tier3,

    /// <summary>SQL of our own compiler: may also use its parameters and <c>OPENJSON(@parameter)</c>.</summary>
    Compiled,
}
