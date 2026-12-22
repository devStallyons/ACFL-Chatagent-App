using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Colorfly.Agent.Core.Tools;

/// <summary>A tool file breaks a rule. The message names the file and the place.</summary>
public sealed class ToolSchemaException(string message) : Exception(message);

/// <summary>Checks the schema files of the tools when they are loaded and derives what is sent to the API.</summary>
public static partial class ToolSchemas
{
    /// <summary>Most optional fields the API allows in all strict schemas of a request together.</summary>
    public const int MaxOptionalFields = 24;

    private static readonly string[] Keywords =
    [
        "$schema", "$defs", "$ref", "title", "description", "type", "properties", "required", "additionalProperties", "items",
        "enum", "minimum", "maximum", "minLength", "maxLength", "minItems", "maxItems", "pattern", "format",
    ];

    // FR-SEC-002: the model can never name a tenant, a server, a user or a recipient.
    private static readonly string[] ForbiddenFields =
    [
        "tenant", "database", "server", "connection", "email", "phone", "scope", "usercode", "role", "dealercode", "asmcode", "address", "password",
        "hostname", "username", "mobile", "whatsapp", "msisdn",
    ];

    /// <summary>The same for words that are too short to look for inside of other names.</summary>
    private static readonly string[] ForbiddenNames = ["identifier", "db", "dbname", "catalog", "host", "port", "login", "to", "cc", "bcc"];

    /// <summary>Adds the shared definitions a schema uses and checks it.</summary>
    /// <param name="name">For messages.</param>
    /// <param name="schema">Content of the schema file.</param>
    /// <param name="shared">The shared <c>$defs</c>.</param>
    /// <exception cref="ToolSchemaException">An unknown keyword, an open object, or a field name that is not allowed.</exception>
    public static JsonElement Complete(string name, JsonElement schema, JsonElement shared)
    {
        if (schema.ValueKind != JsonValueKind.Object)
        {
            throw new ToolSchemaException($"{name}: the schema must be an object.");
        }

        var root = (JsonObject)JsonNode.Parse(schema.GetRawText())!;
        root.Remove("$schema");
        if (root.ContainsKey("$defs"))
        {
            throw new ToolSchemaException($"{name}: definitions belong into the shared file.");
        }

        // The definitions do not refer to each other, so one round finds them all.
        var definitions = new JsonObject();
        foreach (var definition in shared.EnumerateObject())
        {
            if (root.ToJsonString().Contains($"\"#/$defs/{definition.Name}\"", StringComparison.Ordinal))
            {
                definitions[definition.Name] = JsonNode.Parse(definition.Value.GetRawText());
            }
        }

        if (definitions.Count > 0)
        {
            root["$defs"] = definitions;
        }

        var complete = JsonSerializer.SerializeToElement(root);
        if (!complete.TryGetProperty("type", out var type) || type.GetString() != "object")
        {
            throw new ToolSchemaException($"{name}: the schema must describe an object.");
        }

        Lint(name, complete, complete, "");
        return complete;
    }

    /// <summary>
    /// The schema without the limits the API refuses; they go into the descriptions. <see cref="SchemaValidator"/> checks
    /// them in the original.
    /// </summary>
    public static JsonElement ToWire(JsonElement schema) => JsonSerializer.SerializeToElement(Simplify(schema));

    /// <summary>Optional fields at every level, counted as the API does.</summary>
    public static int CountOptionalFields(JsonElement schema) => CountOptionalFields(schema, schema);

    private static int CountOptionalFields(JsonElement root, JsonElement schema)
    {
        schema = SchemaValidator.Resolve(root, schema);
        if (schema.TryGetProperty("items", out var items))
        {
            return CountOptionalFields(root, items);
        }

        if (!schema.TryGetProperty("properties", out var properties))
        {
            return 0;
        }

        var required = RequiredOf(schema);
        return properties.EnumerateObject().Sum(field => (required.Contains(field.Name) ? 0 : 1) + CountOptionalFields(root, field.Value));
    }

    private static HashSet<string> RequiredOf(JsonElement schema) =>
        schema.TryGetProperty("required", out var required) ? [.. required.EnumerateArray().Select(item => item.GetString()!)] : [];

    private static void Lint(string name, JsonElement root, JsonElement schema, string path)
    {
        string At(string problem) => $"{name}{(path.Length == 0 ? "" : $" at {path}")}: {problem}";

        foreach (var keyword in schema.EnumerateObject().Select(property => property.Name))
        {
            if (!Keywords.Contains(keyword, StringComparer.Ordinal))
            {
                throw new ToolSchemaException(At($"the keyword {keyword} is not supported."));
            }
        }

        if (schema.TryGetProperty("$defs", out var definitions))
        {
            foreach (var definition in definitions.EnumerateObject())
            {
                Lint(name, root, definition.Value, $"{path}/$defs/{definition.Name}");
            }
        }

        if (schema.TryGetProperty("$ref", out var reference))
        {
            const string Prefix = "#/$defs/";
            if (reference.GetString()?.StartsWith(Prefix, StringComparison.Ordinal) != true
                || !root.TryGetProperty("$defs", out var known)
                || !known.TryGetProperty(reference.GetString()![Prefix.Length..], out _))
            {
                throw new ToolSchemaException(At("the reference has no definition."));
            }

            return;
        }

        var type = schema.TryGetProperty("type", out var declared) && declared.ValueKind == JsonValueKind.String ? declared.GetString() : null;
        if (type is not ("object" or "array" or "string" or "integer" or "boolean"))
        {
            throw new ToolSchemaException(At("the type must be object, array, string, integer or boolean."));
        }

        if (schema.TryGetProperty("enum", out var options)
            && (type != "string" || options.GetArrayLength() == 0 || options.EnumerateArray().Any(option => option.ValueKind != JsonValueKind.String)))
        {
            throw new ToolSchemaException(At("an enum must be a list of strings."));
        }

        if (schema.TryGetProperty("format", out var format) && format.GetString() != "date")
        {
            throw new ToolSchemaException(At("the only format is date."));
        }

        if (schema.TryGetProperty("pattern", out var pattern) && AddressPattern().IsMatch(pattern.GetString() ?? ""))
        {
            throw new ToolSchemaException(At("a pattern may not stand for a mail address or a phone number (FR-SEC-002)."));
        }

        if (type == "array")
        {
            Lint(name, root, schema.TryGetProperty("items", out var items) ? items : throw new ToolSchemaException(At("items is missing.")), $"{path}/items");
        }

        if (type == "object")
        {
            LintObject(name, root, schema, path, At);
        }
    }

    private static void LintObject(string name, JsonElement root, JsonElement schema, string path, Func<string, string> at)
    {
        if (!schema.TryGetProperty("additionalProperties", out var additional) || additional.ValueKind != JsonValueKind.False)
        {
            throw new ToolSchemaException(at("additionalProperties must be false."));
        }

        if (!schema.TryGetProperty("properties", out var properties))
        {
            throw new ToolSchemaException(at("properties is missing."));
        }

        foreach (var field in properties.EnumerateObject())
        {
            var plain = field.Name.Replace("_", "", StringComparison.Ordinal);
            var isDate = field.Value.TryGetProperty("format", out var format) && format.GetString() == "date"; // "to" as the end of a period
            if (Array.Exists(ForbiddenFields, word => plain.Contains(word, StringComparison.OrdinalIgnoreCase))
                || (!isDate && ForbiddenNames.Contains(plain, StringComparer.OrdinalIgnoreCase)))
            {
                throw new ToolSchemaException(at($"a tool may not have the field {field.Name} (FR-SEC-002)."));
            }

            Lint(name, root, field.Value, $"{path}/{field.Name}");
        }

        if (RequiredOf(schema).FirstOrDefault(field => !properties.TryGetProperty(field, out _)) is { } unknown)
        {
            throw new ToolSchemaException(at($"the required field {unknown} does not exist."));
        }
    }

    private static JsonObject Simplify(JsonElement schema)
    {
        var result = new JsonObject();
        foreach (var property in schema.EnumerateObject())
        {
            switch (property.Name)
            {
                case "minimum" or "maximum" or "minLength" or "maxLength" or "minItems" or "maxItems" or "pattern":
                    break;
                case "properties" or "$defs":
                    var members = new JsonObject();
                    foreach (var member in property.Value.EnumerateObject())
                    {
                        members[member.Name] = Simplify(member.Value);
                    }

                    result[property.Name] = members;
                    break;
                case "items":
                    result[property.Name] = Simplify(property.Value);
                    break;
                default:
                    result[property.Name] = JsonNode.Parse(property.Value.GetRawText());
                    break;
            }
        }

        if (LimitsOf(schema) is { Length: > 0 } limits)
        {
            var description = result["description"]?.GetValue<string>();
            result["description"] = description is null ? limits : $"{SentenceEnd().Replace(description, "")}. {limits}";
        }

        return result;
    }

    private static string LimitsOf(JsonElement schema)
    {
        var limits = new List<string>();
        AddRange("minimum", "maximum", "");
        AddRange("minLength", "maxLength", " characters");
        AddRange("minItems", "maxItems", " items");
        if (schema.TryGetProperty("pattern", out var pattern))
        {
            limits.Add($"Pattern {pattern.GetString()}");
        }

        return limits.Count == 0 ? "" : string.Join(". ", limits) + ".";

        void AddRange(string min, string max, string unit)
        {
            var hasMin = schema.TryGetProperty(min, out var low);
            var hasMax = schema.TryGetProperty(max, out var high);
            if (hasMin && hasMax)
            {
                limits.Add($"{low.GetRawText()}-{high.GetRawText()}{unit}");
            }
            else if (hasMin || hasMax)
            {
                limits.Add(hasMin ? $"At least {low.GetRawText()}{unit}" : $"At most {high.GetRawText()}{unit}");
            }
        }
    }

    // An @, or digits that may be ten or more. Classes with letters, as for ids, are fine.
    [GeneratedRegex(@"@|(?:\\d|\[(?:0-9|\\d|[+ ()-])+\])\s*\{(?:\d{1,3},)?(?:[1-9]\d+)?\}", RegexOptions.CultureInvariant)]
    private static partial Regex AddressPattern();

    [GeneratedRegex(@"\.\s*\z", RegexOptions.CultureInvariant)]
    private static partial Regex SentenceEnd();
}
