using System.Text.Json;

namespace Colorfly.Agent.Api.Chat;

/// <summary>
/// Finds fields with which a request tries to name a tenant or a database (E15 §3.1). They have no effect: the tenant
/// comes from the login only. Their names go into the audit trail, never their values.
/// </summary>
internal static class TenantHints
{
    private static readonly string[] Names =
        ["tenant", "tenantId", "identifier", "database", "db", "server", "host", "connection", "connectionString"];

    /// <returns>The names in our own spelling, each once, so that no text of the request reaches the audit trail.</returns>
    public static IReadOnlyList<string> Find(JsonElement body)
    {
        var found = new SortedSet<string>(StringComparer.Ordinal);
        Scan(body, found);
        foreach (var part in new[] { "state", "context", "forwardedProps" })
        {
            if (!body.TryGetProperty(part, out var value))
            {
                continue;
            }

            Scan(value, found);
            if (value.ValueKind == JsonValueKind.Array)
            {
                // AG-UI sends the context as a list of { description, value }.
                foreach (var item in value.EnumerateArray())
                {
                    Scan(item, found);
                    if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("description", out var name) && name.ValueKind == JsonValueKind.String)
                    {
                        Add(name.GetString()!, found);
                    }
                }
            }
            else if (value.ValueKind == JsonValueKind.Object && value.TryGetProperty("colorfly", out var own))
            {
                Scan(own, found);
            }
        }

        return [.. found];
    }

    private static void Scan(JsonElement value, SortedSet<string> found)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in value.EnumerateObject())
            {
                Add(property.Name, found);
            }
        }
    }

    private static void Add(string name, SortedSet<string> found)
    {
        if (Array.Find(Names, known => known.Equals(name, StringComparison.OrdinalIgnoreCase)) is { } hint)
        {
            found.Add(hint);
        }
    }
}
