using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Colorfly.Agent.Catalogue.Loading;

/// <summary>Reads a YAML file as JSON, so that one schema and one set of records describe the files.</summary>
internal static partial class YamlJson
{
    private static readonly JsonSerializerOptions Quoting = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static readonly string[] Reserved = ["null", "true", "false", "yes", "no", "on", "off", "y", "n"];

    /// <summary>
    /// Writes JSON as block YAML that <see cref="Read"/> gives back as it was: lists of plain values in brackets, texts
    /// without quotes only where YAML cannot read them as anything else.
    /// </summary>
    public static string Write(JsonNode? node)
    {
        var text = new StringBuilder();
        if (node is JsonObject { Count: > 0 } map)
        {
            WriteMap(text, map, 0, inline: false);
        }
        else
        {
            text.Append(Flow(node)).Append('\n');
        }

        return text.ToString();
    }

    private static void WriteMap(StringBuilder text, JsonObject map, int indent, bool inline)
    {
        foreach (var (key, value) in map)
        {
            if (!inline)
            {
                text.Append(' ', indent);
            }

            inline = false;
            text.Append(Scalar(JsonValue.Create(key))).Append(':');
            switch (value)
            {
                case JsonObject { Count: > 0 } inner:
                    text.Append('\n');
                    WriteMap(text, inner, indent + 2, inline: false);
                    break;
                case JsonArray list when list.Any(item => item is JsonObject or JsonArray):
                    text.Append('\n');
                    WriteList(text, list, indent + 2);
                    break;
                default:
                    text.Append(' ').Append(Flow(value)).Append('\n');
                    break;
            }
        }
    }

    private static void WriteList(StringBuilder text, JsonArray list, int indent)
    {
        foreach (var item in list)
        {
            text.Append(' ', indent).Append("- ");
            if (item is JsonObject { Count: > 0 } map)
            {
                WriteMap(text, map, indent + 2, inline: true);
            }
            else
            {
                text.Append(Flow(item)).Append('\n');
            }
        }
    }

    /// <summary>A value on one line: a scalar, or an object or list in brackets.</summary>
    private static string Flow(JsonNode? node) => node switch
    {
        JsonObject map => "{" + string.Join(", ", map.Select(pair => $"{Scalar(JsonValue.Create(pair.Key))}: {Flow(pair.Value)}")) + "}",
        JsonArray list => "[" + string.Join(", ", list.Select(Flow)) + "]",
        _ => Scalar(node),
    };

    private static string Scalar(JsonNode? node)
    {
        if (node is null)
        {
            return "null";
        }

        if (node.GetValueKind() != JsonValueKind.String)
        {
            return node.ToJsonString();
        }

        var text = node.GetValue<string>();
        return PlainText().IsMatch(text) && !Reserved.Contains(text, StringComparer.OrdinalIgnoreCase)
            ? text
            : JsonSerializer.Serialize(text, Quoting);
    }

    [GeneratedRegex(@"\A[A-Za-z_]([A-Za-z0-9_./() -]*[A-Za-z0-9_.)])?\z", RegexOptions.CultureInvariant)]
    private static partial Regex PlainText();
    /// <exception cref="FormatException">The text is not one YAML document. The message has the line.</exception>
    public static JsonNode? Read(string text)
    {
        var stream = new YamlStream();
        try
        {
            using var reader = new StringReader(text);
            stream.Load(reader);
        }
        catch (YamlException ex)
        {
            throw new FormatException(string.Create(CultureInfo.InvariantCulture, $"line {ex.Start.Line} is not valid YAML"));
        }
        catch (InvalidOperationException)
        {
            // Some mistakes, for example a list without its closing bracket, are too much for the parser. It does not say where.
            throw new FormatException("it is not valid YAML; look for a missing bracket or quotation mark");
        }

        return stream.Documents.Count == 1 ? Convert(stream.Documents[0].RootNode) : throw new FormatException("it must have exactly one YAML document");
    }

    private static JsonNode? Convert(YamlNode node) => node switch
    {
        YamlMappingNode map => new JsonObject(map.Children.Select(pair => KeyValuePair.Create(KeyOf(pair.Key), Convert(pair.Value)))),
        YamlSequenceNode list => new JsonArray([.. list.Children.Select(Convert)]),
        YamlScalarNode { Style: ScalarStyle.Plain } scalar => Plain(scalar.Value ?? ""),
        YamlScalarNode scalar => JsonValue.Create(scalar.Value),
        _ => throw new FormatException(string.Create(CultureInfo.InvariantCulture, $"line {node.Start.Line} has something that is not supported")),
    };

    private static string KeyOf(YamlNode node) => (node as YamlScalarNode)?.Value ?? throw new FormatException("a key is not a text");

    /// <summary>Only the JSON words and numbers are typed. Everything else is text, also <c>no</c>, <c>on</c> and dates.</summary>
    private static JsonValue? Plain(string value) => value switch
    {
        "" or "null" or "~" => null,
        "true" => JsonValue.Create(true),
        "false" => JsonValue.Create(false),
        _ when int.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var whole) => JsonValue.Create(whole),
        _ when decimal.TryParse(value, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var number)
            => JsonValue.Create(number),
        _ => JsonValue.Create(value),
    };
}
