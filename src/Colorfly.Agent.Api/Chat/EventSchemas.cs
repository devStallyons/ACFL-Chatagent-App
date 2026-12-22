using System.Collections.Frozen;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Colorfly.Agent.Api.Chat;

/// <summary>
/// The JSON Schemas of the <c>colorfly.*</c> events in <c>contracts/events</c>, embedded in the build. In Development the
/// event stream checks every custom event against them before it is sent (E03 §5.10, TC-API-015).
/// </summary>
/// <remarks>
/// A small validator of its own for the keywords these files use: <c>type</c>, <c>properties</c>, <c>required</c>,
/// <c>additionalProperties</c>, <c>items</c>, <c>minItems</c>, <c>maxItems</c>, <c>enum</c>, <c>const</c>, <c>minimum</c>,
/// <c>maximum</c>, <c>minLength</c>, <c>maxLength</c>, <c>pattern</c>, <c>allOf</c>, <c>anyOf</c>, <c>oneOf</c>, <c>not</c>,
/// <c>if</c>/<c>then</c>/<c>else</c> and local <c>$ref</c>. <c>format</c> is a note only, as the standard allows. A keyword
/// that it does not know fails the check, so that a new schema cannot pass by being misunderstood.
/// </remarks>
internal sealed class EventSchemas
{
    private const string Prefix = "contracts.events.";

    private static readonly FrozenSet<string> Notes = FrozenSet.Create(
        StringComparer.Ordinal, "$schema", "$id", "$defs", "$comment", "title", "description", "format", "examples", "default");

    private readonly FrozenDictionary<string, JsonElement> byName;

    private EventSchemas(FrozenDictionary<string, JsonElement> byName) => this.byName = byName;

    /// <summary>All schemas, by event name (the <c>title</c> of each file).</summary>
    public static EventSchemas Embedded { get; } = Load();

    public IEnumerable<string> Names => byName.Keys;

    /// <summary>What is wrong with the value of an event, each issue with its JSON path; empty when it is valid.</summary>
    public IReadOnlyList<string> Check(string eventName, JsonElement value)
    {
        if (!byName.TryGetValue(eventName, out var schema))
        {
            return [$"{eventName}: no schema in contracts/events"];
        }

        var issues = new List<string>();
        Validate(schema, schema, value, "$", issues);
        return issues;
    }

    /// <summary>Checks a value against a schema inside a document, such as one of <c>contracts/openapi.json</c>.</summary>
    /// <param name="document">What the <c>$ref</c> of the schema point into.</param>
    /// <param name="schema">The schema.</param>
    /// <param name="value">The value.</param>
    public static IReadOnlyList<string> Check(JsonElement document, JsonElement schema, JsonElement value)
    {
        var issues = new List<string>();
        Validate(document, schema, value, "$", issues);
        return issues;
    }

    private static EventSchemas Load()
    {
        var assembly = typeof(EventSchemas).Assembly;
        var schemas = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var resource in assembly.GetManifestResourceNames().Where(n => n.StartsWith(Prefix, StringComparison.Ordinal)))
        {
            using var stream = assembly.GetManifestResourceStream(resource)!;
            using var document = JsonDocument.Parse(stream);
            var schema = document.RootElement.Clone();
            schemas.Add(schema.GetProperty("title").GetString()!, schema);
        }

        return new(schemas.ToFrozenDictionary(StringComparer.Ordinal));
    }

    private static void Validate(JsonElement root, JsonElement schema, JsonElement value, string path, List<string> issues)
    {
        if (schema.ValueKind == JsonValueKind.True)
        {
            return;
        }

        if (schema.ValueKind == JsonValueKind.False)
        {
            issues.Add($"{path}: not allowed");
            return;
        }

        foreach (var keyword in schema.EnumerateObject())
        {
            var rule = keyword.Value;
            switch (keyword.Name)
            {
                case "$ref":
                    Validate(root, Resolve(root, rule.GetString()!), value, path, issues);
                    break;
                case "type":
                    var types = rule.ValueKind == JsonValueKind.Array ? rule.EnumerateArray().Select(t => t.GetString()!).ToList() : [rule.GetString()!];
                    if (!types.Exists(type => IsOfType(value, type)))
                    {
                        issues.Add($"{path}: must be {string.Join(" or ", types)}");
                    }

                    break;
                case "enum":
                    if (!rule.EnumerateArray().Any(allowed => JsonElement.DeepEquals(allowed, value)))
                    {
                        issues.Add($"{path}: must be one of {rule.GetRawText()}");
                    }

                    break;
                case "const":
                    if (!JsonElement.DeepEquals(rule, value))
                    {
                        issues.Add($"{path}: must be {rule.GetRawText()}");
                    }

                    break;
                case "required" when value.ValueKind == JsonValueKind.Object:
                    foreach (var name in rule.EnumerateArray().Select(n => n.GetString()!).Where(n => !value.TryGetProperty(n, out _)))
                    {
                        issues.Add($"{path}: required property '{name}' is missing");
                    }

                    break;
                case "properties" when value.ValueKind == JsonValueKind.Object:
                    foreach (var property in rule.EnumerateObject())
                    {
                        if (value.TryGetProperty(property.Name, out var child))
                        {
                            Validate(root, property.Value, child, $"{path}.{property.Name}", issues);
                        }
                    }

                    break;
                case "additionalProperties" when value.ValueKind == JsonValueKind.Object:
                    var known = schema.TryGetProperty("properties", out var properties) ? properties : default;
                    foreach (var property in value.EnumerateObject()
                        .Where(p => known.ValueKind != JsonValueKind.Object || !known.TryGetProperty(p.Name, out _)))
                    {
                        Validate(root, rule, property.Value, $"{path}.{property.Name}", issues);
                    }

                    break;
                case "items" when value.ValueKind == JsonValueKind.Array:
                    var index = 0;
                    foreach (var item in value.EnumerateArray())
                    {
                        Validate(root, rule, item, $"{path}[{index++}]", issues);
                    }

                    break;
                case "minItems" when value.ValueKind == JsonValueKind.Array && value.GetArrayLength() < rule.GetInt32():
                    issues.Add($"{path}: must have at least {rule.GetInt32()} items");
                    break;
                case "maxItems" when value.ValueKind == JsonValueKind.Array && value.GetArrayLength() > rule.GetInt32():
                    issues.Add($"{path}: must have at most {rule.GetInt32()} items");
                    break;
                case "minimum" when value.ValueKind == JsonValueKind.Number && value.GetDouble() < rule.GetDouble():
                    issues.Add($"{path}: must be at least {rule.GetRawText()}");
                    break;
                case "maximum" when value.ValueKind == JsonValueKind.Number && value.GetDouble() > rule.GetDouble():
                    issues.Add($"{path}: must be at most {rule.GetRawText()}");
                    break;
                case "minLength" when value.ValueKind == JsonValueKind.String && CodePoints(value) < rule.GetInt32():
                    issues.Add($"{path}: must have at least {rule.GetInt32()} characters");
                    break;
                case "maxLength" when value.ValueKind == JsonValueKind.String && CodePoints(value) > rule.GetInt32():
                    issues.Add($"{path}: must have at most {rule.GetInt32()} characters");
                    break;
                case "pattern" when value.ValueKind == JsonValueKind.String
                    && !Regex.IsMatch(value.GetString()!, rule.GetString()!, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)):
                    issues.Add($"{path}: must match {rule.GetString()}");
                    break;
                case "allOf":
                    foreach (var part in rule.EnumerateArray())
                    {
                        Validate(root, part, value, path, issues);
                    }

                    break;
                case "anyOf":
                    if (!rule.EnumerateArray().Any(part => Passes(root, part, value, path)))
                    {
                        issues.Add($"{path}: matches none of anyOf");
                    }

                    break;
                case "oneOf":
                    if (rule.EnumerateArray().Count(part => Passes(root, part, value, path)) != 1)
                    {
                        issues.Add($"{path}: must match exactly one of oneOf");
                    }

                    break;
                case "not":
                    if (Passes(root, rule, value, path))
                    {
                        issues.Add($"{path}: must not match {rule.GetRawText()}");
                    }

                    break;
                case "if":
                    var branch = Passes(root, rule, value, path) ? "then" : "else";
                    if (schema.TryGetProperty(branch, out var then))
                    {
                        Validate(root, then, value, path, issues);
                    }

                    break;
                case "required" or "properties" or "additionalProperties" or "items" or "minItems" or "maxItems" or "minimum" or "maximum"
                    or "minLength" or "maxLength" or "pattern" or "then" or "else":
                    break; // not for this kind of value, or part of "if"
                default:
                    if (!Notes.Contains(keyword.Name))
                    {
                        issues.Add($"{path}: the schema keyword '{keyword.Name}' is not supported");
                    }

                    break;
            }
        }
    }

    private static bool Passes(JsonElement root, JsonElement schema, JsonElement value, string path)
    {
        var issues = new List<string>();
        Validate(root, schema, value, path, issues);
        return issues.Count == 0;
    }

    private static JsonElement Resolve(JsonElement root, string reference)
    {
        if (!reference.StartsWith("#/", StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Only local references are supported: {reference}");
        }

        var target = root;
        foreach (var segment in reference[2..].Split('/'))
        {
            target = target.GetProperty(segment.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal));
        }

        return target;
    }

    private static bool IsOfType(JsonElement value, string type) => type switch
    {
        "object" => value.ValueKind == JsonValueKind.Object,
        "array" => value.ValueKind == JsonValueKind.Array,
        "string" => value.ValueKind == JsonValueKind.String,
        "number" => value.ValueKind == JsonValueKind.Number,
        "integer" => value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var number) && decimal.Truncate(number) == number,
        "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
        "null" => value.ValueKind == JsonValueKind.Null,
        _ => throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture, $"Unknown schema type {type}")),
    };

    private static int CodePoints(JsonElement value) => value.GetString()!.EnumerateRunes().Count();
}
