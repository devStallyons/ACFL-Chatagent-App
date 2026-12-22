using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Colorfly.Agent.Eval.Golden;

/// <summary>
/// Reads the fields of one mapping of a YAML file, and collects every mistake instead of stopping at the first one. A
/// field that nobody has asked for is a mistake too: it is usually a typing error.
/// </summary>
internal sealed class YamlFields(JsonObject map, string where, List<GoldenIssue> issues)
{
    private readonly HashSet<string> known = new(StringComparer.Ordinal);

    public string Where { get; set; } = where;

    public bool Has(string name) => Take(name) is not null;

    public string? Text(string name, bool required = false, int max = 4_000)
    {
        var node = Take(name);
        if (node is null)
        {
            if (required)
            {
                Add(name, "is missing");
            }

            return null;
        }

        // An unquoted 2026 is a number for YAML and a text for whoever wrote it.
        var text = node is JsonValue value && node.GetValueKind() is JsonValueKind.String or JsonValueKind.Number ? node.ToString().Trim() : null;
        if (text is null || text.Length == 0 || text.Length > max)
        {
            Add(name, string.Create(CultureInfo.InvariantCulture, $"must be a text with 1 to {max} characters"));
            return null;
        }

        return text;
    }

    public string? OneOf(string name, IReadOnlyCollection<string> allowed, bool required = false)
    {
        var text = Text(name, required);
        if (text is not null && !allowed.Contains(text))
        {
            Add(name, $"must be one of {string.Join(", ", allowed)}");
            return null;
        }

        return text;
    }

    public bool Flag(string name)
    {
        switch (Take(name))
        {
            case null:
                return false;
            case { } node when node.GetValueKind() is JsonValueKind.True or JsonValueKind.False:
                return node.GetValue<bool>();
            default:
                Add(name, "must be true or false");
                return false;
        }
    }

    public int? Number(string name)
    {
        switch (Take(name))
        {
            case null:
                return null;
            case JsonValue value when value.TryGetValue<int>(out var number):
                return number;
            default:
                Add(name, "must be a whole number");
                return null;
        }
    }

    public decimal? Amount(string name)
    {
        switch (Take(name))
        {
            case null:
                return null;
            case JsonValue value when value.GetValueKind() == JsonValueKind.Number && decimal.TryParse(value.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var number):
                return number;
            default:
                Add(name, "must be a number");
                return null;
        }
    }

    /// <summary>A time with an offset: without one it would depend on the computer.</summary>
    public DateTimeOffset? Time(string name, bool required = false)
    {
        var text = Text(name, required);
        if (text is null)
        {
            return null;
        }

        if (DateTimeOffset.TryParseExact(text, ["yyyy-MM-dd'T'HH:mmzzz", "yyyy-MM-dd'T'HH:mm:sszzz"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
        {
            return time;
        }

        Add(name, "must be a time such as 2026-12-11T10:00:00+05:30");
        return null;
    }

    public IReadOnlyList<string> Texts(string name, bool required = false)
    {
        switch (Take(name))
        {
            case null:
                if (required)
                {
                    Add(name, "is missing");
                }

                return [];
            case JsonArray list when list.All(item => item?.GetValueKind() == JsonValueKind.String):
                return [.. list.Select(item => item!.GetValue<string>())];
            default:
                Add(name, "must be a list of texts");
                return [];
        }
    }

    public IReadOnlyList<JsonNode?> List(string name)
    {
        if (Take(name) is JsonArray list)
        {
            return [.. list];
        }

        Add(name, "must be a list");
        return [];
    }

    /// <summary>The fields of a mapping below this one; null when there is none.</summary>
    public YamlFields? Map(string name, bool required = false)
    {
        switch (Take(name))
        {
            case null:
                if (required)
                {
                    Add(name, "is missing");
                }

                return null;
            case JsonObject item:
                return new(item, Where, issues);
            default:
                Add(name, "must be a mapping");
                return null;
        }
    }

    /// <summary>The same for an item of a list.</summary>
    public YamlFields Sub(JsonObject item) => new(item, Where, issues);

    /// <summary>The value as it is.</summary>
    public JsonNode? Node(string name) => Take(name);

    public void Add(string name, string problem) => issues.Add(new(Where, $"{name} {problem}"));

    /// <summary>Call it last: reports the fields that were never asked for.</summary>
    public void Done(string inside = "")
    {
        foreach (var name in map.Select(field => field.Key).Where(name => !known.Contains(name)))
        {
            Add(inside + name, "is not a field of the format");
        }
    }

    private JsonNode? Take(string name)
    {
        known.Add(name);
        return map[name];
    }
}
