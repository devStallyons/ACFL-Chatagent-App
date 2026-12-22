using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Colorfly.Agent.Core.Text;

/// <summary>Takes personal data and secrets out of texts for the audit trail and the logs (BR-AUD-E13-08 to -10).</summary>
public static partial class Redactor
{
    public const string Hidden = "[redacted]";

    private const string Id = "[ID]";

    // JavaScriptEncoder: the text goes to the database, never into HTML.
    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static readonly string[] SensitiveNames = ["secret", "password", "authorization", "address", "phone", "email", "apikey", "api_key", "connectionstring"];

    /// <summary>
    /// For texts of people: also hides mail addresses, Indian mobile numbers, and numbers that look like an Aadhaar or
    /// PAN. A number with ten digits that is an amount is hidden as well.
    /// </summary>
    public static string MaskText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        text = MaskSecrets(text);
        text = Mobile().Replace(text, match =>
        {
            var digits = string.Concat(match.Value.Where(char.IsDigit));
            return $"+91******{digits[^4..]}";
        });
        return Pan().Replace(Aadhaar().Replace(text, Id), Id);
    }

    /// <summary>The same for every text in a JSON document, which stays one.</summary>
    public static string MaskJson(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        return Mask(JsonNode.Parse(json))?.ToJsonString(Json) ?? "null";
    }

    /// <summary>For logs: keys of the model service, secrets of tenants and mail addresses. Ids and numbers stay as they are.</summary>
    public static string MaskSecrets(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return Email().Replace(Secret().Replace(text, Hidden), "$1***@$2***.$3");
    }

    /// <summary>Whether a property with this name must never be logged, whatever it holds.</summary>
    public static bool IsSensitiveName(string name) =>
        Array.Exists(SensitiveNames, part => name.Contains(part, StringComparison.OrdinalIgnoreCase));

    private static JsonNode? Mask(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject item:
                return new JsonObject(item.Select(field => KeyValuePair.Create(field.Key, Mask(field.Value))));
            case JsonArray items:
                return new JsonArray([.. items.Select(Mask)]);
            case JsonValue value when value.GetValueKind() == JsonValueKind.String:
                return JsonValue.Create(MaskText(value.GetValue<string>()));
            default:
                return node?.DeepClone();
        }
    }

    [GeneratedRegex(@"\bsk[-_][A-Za-z0-9_-]{20,}", RegexOptions.CultureInvariant)]
    private static partial Regex Secret();

    [GeneratedRegex(@"([A-Za-z0-9])[A-Za-z0-9._%+-]*@([A-Za-z0-9])[A-Za-z0-9.-]*\.([A-Za-z]{2,})", RegexOptions.CultureInvariant)]
    private static partial Regex Email();

    // With +91, 91 or 0 in front or not, and with spaces or hyphens or not; also with the digits of Hindi.
    [GeneratedRegex(@"(?<![\dA-Za-z])(?:\+?91[ -]?|0)?[6-9६-९]\d(?:[ -]?\d){8}(?![\dA-Za-z])", RegexOptions.CultureInvariant)]
    private static partial Regex Mobile();

    [GeneratedRegex(@"(?<![\dA-Za-z])\d{4}[ -]?\d{4}[ -]?\d{4}(?![\dA-Za-z])", RegexOptions.CultureInvariant)]
    private static partial Regex Aadhaar();

    [GeneratedRegex(@"\b[A-Za-z]{5}\d{4}[A-Za-z]\b", RegexOptions.CultureInvariant)]
    private static partial Regex Pan();
}
