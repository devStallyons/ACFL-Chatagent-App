using System.Collections.Frozen;
using Colorfly.Agent.Core.Runs;

namespace Colorfly.Agent.Core.Tools;

/// <summary>Decides which tools a run has and finds their backends (BR-AGT-E05-16).</summary>
public sealed class ToolRegistry
{
    private readonly FrozenDictionary<string, IToolBackend> backends;

    /// <exception cref="InvalidOperationException">Two backends for the same tool.</exception>
    public ToolRegistry(IEnumerable<IToolBackend> backends)
    {
        ArgumentNullException.ThrowIfNull(backends);
        var byName = new Dictionary<string, IToolBackend>(StringComparer.Ordinal);
        foreach (var backend in backends)
        {
            if (!byName.TryAdd(backend.Name, backend))
            {
                throw new InvalidOperationException($"The tool {backend.Name} has two backends.");
            }
        }

        this.backends = byName.ToFrozenDictionary(StringComparer.Ordinal);
    }

    /// <summary>
    /// The tools of a run, in the order of the manifest. They follow from the role and the settings of the tenant only;
    /// nothing in the request can add one.
    /// </summary>
    public IReadOnlyList<ToolDefinition> For(TenantUserContext caller, IReadOnlyList<ToolDefinition> manifest)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(manifest);
        var tier3 = MayUseTier3(caller);
        return [.. manifest.Where(tool => (!tool.Tier3Only || tier3) && (tool.Kind == ToolKind.Control || backends.ContainsKey(tool.Name)))];
    }

    public static bool MayUseTier3(TenantUserContext caller)
    {
        ArgumentNullException.ThrowIfNull(caller);
        var settings = caller.Tenant.Settings.Tier3;
        return settings.Enabled && settings.Roles.Contains(caller.Role, StringComparer.Ordinal);
    }

    /// <exception cref="KeyNotFoundException">The tool is not among those of <see cref="For"/>.</exception>
    public IToolBackend BackendOf(string name) => backends[name];
}
