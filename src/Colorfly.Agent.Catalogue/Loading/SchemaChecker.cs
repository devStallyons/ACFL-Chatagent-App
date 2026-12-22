using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Colorfly.Agent.Catalogue.Loading;

/// <param name="Path">Like <c>output[3].name</c>; empty for the whole file.</param>
/// <param name="Message">What is wrong.</param>
internal sealed record SchemaProblem(string Path, string Message);

/// <summary>
/// Checks data files against <c>schemas/catalogue</c> and finds every problem at once. It knows the part of JSON Schema that
/// these files use; another keyword in a schema is an error of ours and throws.
/// </summary>
internal sealed class SchemaChecker
{
    private const string Prefix = "schemas/";
    private static readonly TimeSpan PatternTimeout = TimeSpan.FromMilliseconds(250);

    private static readonly HashSet<string> Known =
    [
        "$schema", "$id", "$ref", "$defs", "title", "description", "type", "enum", "const", "pattern", "minLength", "maxLength", "minimum",
        "maximum", "minItems", "maxItems", "uniqueItems", "items", "required", "properties", "additionalProperties", "minProperties",
    ];

    private readonly Dictionary<string, JsonObject> schemas = new(StringComparer.Ordinal);

    public SchemaChecker()
    {
        var assembly = typeof(SchemaChecker).Assembly;
        foreach (var name in assembly.GetManifestResourceNames().Where(name => name.StartsWith(Prefix, StringComparison.Ordinal)))
        {
            using var stream = assembly.GetManifestResourceStream(name)!;
            schemas[name[Prefix.Length..]] = JsonNode.Parse(stream)!.AsObject();
        }
    }

    /// <param name="schema">File name without folder, for example <c>metric.schema.json</c>.</param>
    /// <param name="value">The content of the file.</param>
    public IReadOnlyList<SchemaProblem> Check(string schema, JsonNode? value)
    {
        var problems = new List<SchemaProblem>();
        Check(schema, schemas[schema], value, "", problems);
        return problems;
    }

    private void Check(string file, JsonObject schema, JsonNode? value, string path, List<SchemaProblem> problems)
    {
        if (schema.Select(pair => pair.Key).FirstOrDefault(key => !Known.Contains(key)) is { } unknown)
        {
            throw new NotSupportedException($"{file} uses the keyword {unknown}.");
        }

        if (schema["$ref"] is { } reference)
        {
            var (target, definition) = Resolve(file, reference.GetValue<string>());
            Check(target, definition, value, path, problems);
            return;
        }

        if (schema["type"] is { } type && !TypesOf(type).Any(name => IsOfType(value, name)))
        {
            problems.Add(new(path, $"must be {string.Join(" or ", TypesOf(type))}"));
            return;
        }

        if (schema["const"] is { } constant && !JsonNode.DeepEquals(constant, value))
        {
            problems.Add(new(path, $"must be {constant.ToJsonString()}"));
        }

        if (schema["enum"] is JsonArray options && !options.Any(option => JsonNode.DeepEquals(option, value)))
        {
            problems.Add(new(path, $"must be one of {string.Join(", ", options.Select(option => option?.ToString() ?? "null"))}"));
        }

        switch (value)
        {
            case JsonObject map:
                CheckObject(file, schema, map, path, problems);
                break;
            case JsonArray list:
                CheckArray(file, schema, list, path, problems);
                break;
            case JsonValue scalar when scalar.GetValueKind() == JsonValueKind.String:
                CheckText(schema, scalar.GetValue<string>(), path, problems);
                break;
            case JsonValue scalar when scalar.GetValueKind() == JsonValueKind.Number:
                CheckNumber(schema, NumberOf(scalar), path, problems);
                break;
        }
    }

    private void CheckObject(string file, JsonObject schema, JsonObject map, string path, List<SchemaProblem> problems)
    {
        var properties = schema["properties"] as JsonObject ?? [];
        problems.AddRange(Texts(schema["required"]).Where(name => !map.ContainsKey(name)).Select(name => new SchemaProblem(Join(path, name), "is missing")));
        if (schema["minProperties"] is { } least && map.Count < least.GetValue<int>())
        {
            problems.Add(new(path, $"needs at least {least} entries"));
        }

        foreach (var (name, item) in map)
        {
            if (properties[name] is JsonObject declared)
            {
                Check(file, declared, item, Join(path, name), problems);
            }
            else if (schema["additionalProperties"] is JsonObject any)
            {
                Check(file, any, item, Join(path, name), problems);
            }
            else if (schema["additionalProperties"]?.GetValueKind() == JsonValueKind.False)
            {
                problems.Add(new(Join(path, name), "is not a known field"));
            }
        }
    }

    private void CheckArray(string file, JsonObject schema, JsonArray list, string path, List<SchemaProblem> problems)
    {
        if (schema["minItems"] is { } least && list.Count < least.GetValue<int>())
        {
            problems.Add(new(path, $"needs at least {least} items"));
        }

        if (schema["maxItems"] is { } most && list.Count > most.GetValue<int>())
        {
            problems.Add(new(path, $"has more than {most} items"));
        }

        if (schema["uniqueItems"] is not null && list.Select(item => item?.ToJsonString()).Distinct(StringComparer.Ordinal).Count() < list.Count)
        {
            problems.Add(new(path, "has an item twice"));
        }

        if (schema["items"] is JsonObject items)
        {
            for (var i = 0; i < list.Count; i++)
            {
                Check(file, items, list[i], string.Create(CultureInfo.InvariantCulture, $"{path}[{i}]"), problems);
            }
        }
    }

    private static void CheckText(JsonObject schema, string text, string path, List<SchemaProblem> problems)
    {
        if (schema["minLength"] is { } least && text.Length < least.GetValue<int>())
        {
            problems.Add(new(path, least.GetValue<int>() == 1 ? "must not be empty" : $"needs at least {least} characters"));
        }

        if (schema["maxLength"] is { } most && text.Length > most.GetValue<int>())
        {
            problems.Add(new(path, $"is longer than {most} characters"));
        }

        if (schema["pattern"] is { } pattern && !Regex.IsMatch(text, pattern.GetValue<string>(), RegexOptions.CultureInvariant, PatternTimeout))
        {
            problems.Add(new(path, $"must match {pattern}"));
        }
    }

    private static void CheckNumber(JsonObject schema, decimal number, string path, List<SchemaProblem> problems)
    {
        if (schema["minimum"] is { } least && number < NumberOf(least.AsValue()))
        {
            problems.Add(new(path, $"must be at least {least}"));
        }

        if (schema["maximum"] is { } most && number > NumberOf(most.AsValue()))
        {
            problems.Add(new(path, $"must be at most {most}"));
        }
    }

    /// <summary>A definition of the same file (<c>#/$defs/x</c>) or of another one (<c>common.schema.json#/$defs/x</c>).</summary>
    private (string File, JsonObject Schema) Resolve(string file, string reference)
    {
        var at = reference.IndexOf('#', StringComparison.Ordinal);
        var target = at == 0 ? file : reference[..at];
        JsonNode? node = schemas[target];
        foreach (var part in reference[(at + 1)..].Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            node = node?[part];
        }

        return (target, node as JsonObject ?? throw new NotSupportedException($"{file} refers to {reference}, which does not exist."));
    }

    private static bool IsOfType(JsonNode? value, string type) => type switch
    {
        "null" => value is null,
        "object" => value is JsonObject,
        "array" => value is JsonArray,
        "string" => value?.GetValueKind() == JsonValueKind.String,
        "boolean" => value?.GetValueKind() is JsonValueKind.True or JsonValueKind.False,
        "number" => value?.GetValueKind() == JsonValueKind.Number,
        "integer" => value?.GetValueKind() == JsonValueKind.Number && decimal.IsInteger(NumberOf(value.AsValue())),
        _ => throw new NotSupportedException($"The type {type} is not known."),
    };

    private static decimal NumberOf(JsonValue value) => decimal.Parse(value.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture);

    private static IEnumerable<string> TypesOf(JsonNode type) => type is JsonArray ? Texts(type) : [type.GetValue<string>()];

    private static IEnumerable<string> Texts(JsonNode? list) => (list as JsonArray ?? []).Select(item => item!.GetValue<string>());

    private static string Join(string path, string name) => path.Length == 0 ? name : $"{path}.{name}";
}
