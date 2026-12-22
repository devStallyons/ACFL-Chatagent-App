using System.Text.Json;

namespace Colorfly.Agent.Core.Scope;

/// <summary>The parameters that carry the row scope into a query (BR-SEC-E15-20, 21).</summary>
public static class ScopeParameters
{
    public static string NameOf(ScopeKey key) => key switch
    {
        ScopeKey.Dealer => "@colorfly_scope",
        ScopeKey.Mdd => "@colorfly_scope_mdd",
        ScopeKey.AccessoryDealer => "@colorfly_scope_accessory",
        _ => throw new ArgumentOutOfRangeException(nameof(key), key, null),
    };

    /// <summary>The codes as a JSON array. An empty array finds no rows.</summary>
    public static string ValueOf(HierarchyScope scope, ScopeKey key)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return JsonSerializer.Serialize(scope.CodesFor(key));
    }
}
