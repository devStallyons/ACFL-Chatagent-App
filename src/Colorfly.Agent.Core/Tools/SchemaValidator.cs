using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Colorfly.Agent.Core.Tools;

/// <summary>
/// Checks JSON against the part of JSON Schema 2020-12 that the tool files use. <see cref="ToolSchemas"/> refuses a file
/// with any other keyword, so no rule of a schema is silently ignored here.
/// </summary>
public static class SchemaValidator
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// The value when it fits, else the first problem. Structured output may return an enum value in other case, so such
    /// a value is accepted and corrected.
    /// </summary>
    public static (JsonElement Value, ToolError? Error) Check(JsonElement schema, JsonElement value)
    {
        JsonNode? node;
        try
        {
            node = value.ValueKind == JsonValueKind.Undefined ? null : JsonNode.Parse(value.GetRawText(), documentOptions: new() { AllowDuplicateProperties = false });
        }
        catch (JsonException)
        {
            return (value, Invalid("", "A field is given twice."));
        }

        var error = Check(schema, schema, ref node, "");
        return error is null ? (JsonSerializer.SerializeToElement(node), null) : (value, error);
    }

    /// <summary>A final <c>$</c> also matches before a last line break in .NET; in JSON Schema it does not.</summary>
    private static string Anchored(string pattern) =>
        pattern.EndsWith('$') && !pattern.EndsWith(@"\$", StringComparison.Ordinal) ? pattern[..^1] + @"\z" : pattern;

    private static ToolError? Check(JsonElement root, JsonElement schema, ref JsonNode? value, string path)
    {
        schema = Resolve(root, schema);
        if (schema.TryGetProperty("enum", out var allowed))
        {
            return CheckEnum(allowed, ref value, path);
        }

        var type = schema.GetProperty("type").GetString();
        var kind = value?.GetValueKind() ?? JsonValueKind.Null;
        switch (type)
        {
            case "object":
                return kind == JsonValueKind.Object ? CheckObject(root, schema, (JsonObject)value!, path) : WrongType(path, "an object");
            case "array":
                return kind == JsonValueKind.Array ? CheckArray(root, schema, (JsonArray)value!, path) : WrongType(path, "an array");
            case "string":
                return kind == JsonValueKind.String ? CheckString(schema, value!.GetValue<string>(), path) : WrongType(path, "a string");
            case "boolean":
                return kind is JsonValueKind.True or JsonValueKind.False ? null : WrongType(path, "true or false");
            case "integer":
                return kind == JsonValueKind.Number && TryGetWholeNumber(value!, out var number) ? CheckNumber(schema, number, path) : WrongType(path, "a whole number");
            default:
                throw new InvalidOperationException($"Schema type {type} is not supported.");
        }
    }

    /// <summary>Follows a reference into <c>$defs</c> of the same file.</summary>
    internal static JsonElement Resolve(JsonElement root, JsonElement schema) =>
        schema.TryGetProperty("$ref", out var reference)
            ? root.GetProperty("$defs").GetProperty(reference.GetString()!["#/$defs/".Length..])
            : schema;

    private static ToolError? CheckEnum(JsonElement allowed, ref JsonNode? value, string path)
    {
        var options = allowed.EnumerateArray().Select(option => option.GetString()!).ToList();
        if (value?.GetValueKind() == JsonValueKind.String)
        {
            var text = value.GetValue<string>();
            if (options.Contains(text, StringComparer.Ordinal))
            {
                return null;
            }

            if (options.Find(option => option.Equals(text, StringComparison.OrdinalIgnoreCase)) is { } corrected)
            {
                value = corrected;
                return null;
            }
        }

        return new(ToolErrorCodes.InvalidArguments, $"{Name(path)} must be one of the valid options.", path, options, Retryable: true);
    }

    private static ToolError? CheckObject(JsonElement root, JsonElement schema, JsonObject value, string path)
    {
        var properties = schema.TryGetProperty("properties", out var declared) ? declared : default;
        foreach (var name in value.Select(property => property.Key))
        {
            if (properties.ValueKind != JsonValueKind.Object || !properties.TryGetProperty(name, out _))
            {
                // The name comes from the model, so it is not repeated as if it were ours.
                return Invalid(path, $"{Name(path)} has a field that does not exist.") with { UnknownField = name };
            }
        }

        if (schema.TryGetProperty("required", out var required))
        {
            foreach (var name in required.EnumerateArray().Select(item => item.GetString()!))
            {
                if (!value.ContainsKey(name))
                {
                    return Invalid($"{path}/{name}", $"{Name($"{path}/{name}")} is missing.");
                }
            }
        }

        if (properties.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in properties.EnumerateObject())
            {
                if (!value.TryGetPropertyValue(property.Name, out var item))
                {
                    continue;
                }

                var before = item;
                if (Check(root, property.Value, ref item, $"{path}/{property.Name}") is { } error)
                {
                    return error;
                }

                if (!ReferenceEquals(before, item))
                {
                    value[property.Name] = item;
                }
            }
        }

        return null;
    }

    private static ToolError? CheckArray(JsonElement root, JsonElement schema, JsonArray value, string path)
    {
        if (Limit(schema, "minItems") is { } min && value.Count < min)
        {
            return Invalid(path, $"{Name(path)} must have at least {min} items.");
        }

        if (Limit(schema, "maxItems") is { } max && value.Count > max)
        {
            return Invalid(path, $"{Name(path)} must have at most {max} items.");
        }

        var items = schema.GetProperty("items");
        for (var i = 0; i < value.Count; i++)
        {
            var item = value[i];
            var before = item;
            if (Check(root, items, ref item, string.Create(CultureInfo.InvariantCulture, $"{path}/{i}")) is { } error)
            {
                return error;
            }

            if (!ReferenceEquals(before, item))
            {
                value[i] = item;
            }
        }

        return null;
    }

    private static ToolError? CheckString(JsonElement schema, string value, string path)
    {
        var length = value.EnumerateRunes().Count();
        if (Limit(schema, "minLength") is { } min && length < min)
        {
            return Invalid(path, $"{Name(path)} must have at least {min} characters.");
        }

        if (Limit(schema, "maxLength") is { } max && length > max)
        {
            return Invalid(path, $"{Name(path)} must have at most {max} characters.");
        }

        if (schema.TryGetProperty("pattern", out var pattern)
            && !Regex.IsMatch(value, Anchored(pattern.GetString()!), RegexOptions.CultureInvariant, RegexTimeout))
        {
            return Invalid(path, $"{Name(path)} must match {pattern.GetString()}.");
        }

        return schema.TryGetProperty("format", out _) && !DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)
            ? Invalid(path, $"{Name(path)} must be a date as yyyy-MM-dd.")
            : null;
    }

    private static ToolError? CheckNumber(JsonElement schema, long value, string path)
    {
        var min = Limit(schema, "minimum");
        var max = Limit(schema, "maximum");
        return value < min || value > max ? Invalid(path, $"{Name(path)} must be between {min} and {max}.") : null;
    }

    // 5.0 is a whole number for JSON Schema, but not for the readers behind the tools.
    private static bool TryGetWholeNumber(JsonNode value, out long number) =>
        long.TryParse(value.ToJsonString(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out number);

    private static long? Limit(JsonElement schema, string keyword) => schema.TryGetProperty(keyword, out var limit) ? limit.GetInt64() : null;

    private static ToolError WrongType(string path, string expected) => Invalid(path, $"{Name(path)} must be {expected}.");

    private static ToolError Invalid(string path, string message) => new(ToolErrorCodes.InvalidArguments, message, path, [], Retryable: true);

    /// <summary><c>/timeRange/n</c> as <c>timeRange.n</c>.</summary>
    private static string Name(string path) => path.Length == 0 ? "The input" : path[1..].Replace('/', '.');
}
