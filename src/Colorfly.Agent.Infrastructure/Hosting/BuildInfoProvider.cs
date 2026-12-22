using System.Reflection;
using System.Text.RegularExpressions;
using Colorfly.Agent.Core.Hosting;

namespace Colorfly.Agent.Infrastructure.Hosting;

/// <summary>
/// Reads <c>&lt;version&gt;+&lt;sha&gt;</c>, which the .NET SDK writes from <c>Version</c> and <c>SourceRevisionId</c>.
/// </summary>
public sealed partial class BuildInfoProvider : IBuildInfo
{
    public const string UnknownSha = "0000000000000000000000000000000000000000";

    public BuildInfoProvider(string? informationalVersion, DateTimeOffset buildTimeUtc)
    {
        var parts = (informationalVersion ?? "0.0.0").Split('+', 2);
        Version = parts[0];
        BuildSha = parts.Length == 2 && CommitSha().IsMatch(parts[1]) ? parts[1] : UnknownSha;
        BuildTimeUtc = buildTimeUtc;
    }

    public string Version { get; }

    public string BuildSha { get; }

    public DateTimeOffset BuildTimeUtc { get; }

    /// <summary>
    /// The build time is the write time of the assembly file. A time stamp compiled into the assembly would make
    /// equal sources build different files (<c>Deterministic</c>, E01 §7.3).
    /// </summary>
    public static BuildInfoProvider FromAssembly(Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        return new(
            assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion,
            File.GetLastWriteTimeUtc(assembly.Location));
    }

    [GeneratedRegex("^[0-9a-f]{40}$")]
    private static partial Regex CommitSha();
}
