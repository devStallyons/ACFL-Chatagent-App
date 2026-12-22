using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Colorfly.Agent.Catalogue.Loading;

/// <summary>An example of <c>examples/*.yaml</c> (E06 §5.1, FR-CAT-011).</summary>
/// <param name="Key">The <c>id</c>: a-z, 0-9, _ and -, at most 64 characters, once in the catalogue.</param>
/// <param name="File">Path in the catalogue folder, for messages.</param>
/// <param name="PromotionId">The promotion of the review queue it came from (E14 §3.7), if any.</param>
internal sealed record ExampleEntry(string Key, string File, string Question, string Language, string Sql, IReadOnlyList<string> Tags, Guid? PromotionId);

/// <summary>
/// Reads <c>examples/*.yaml</c> of a catalogue folder: <c>schemaVersion: 1</c>, <c>kind: examples</c> and a list
/// <c>examples</c> of <c>{id, question, language, sql, tags?, promotionId?}</c>. The SQL is not checked here: that needs the guard.
/// </summary>
internal static partial class ExampleFiles
{
    public const string Folder = "examples";
    public const int MaxQuestion = 500;
    public const int MaxSql = 20_000;
    public const int MaxTags = 10;
    public const int MaxTag = 40;

    public static readonly IReadOnlyList<string> Languages = ["en", "hi", "hinglish"];

    private static readonly string[] Fields = ["id", "question", "language", "sql", "tags", "promotionId"];

    /// <returns>The examples, and errors as the field (<c>examples/seed.yaml#id.question</c>) and what is wrong.</returns>
    public static (IReadOnlyList<ExampleEntry> Examples, IReadOnlyList<(string Field, string Message)> Errors) Read(string catalogueFolder)
    {
        ArgumentNullException.ThrowIfNull(catalogueFolder);
        var folder = Path.Combine(catalogueFolder, Folder);
        var examples = new List<ExampleEntry>();
        var errors = new List<(string Field, string Message)>();
        foreach (var path in (Directory.Exists(folder) ? Directory.GetFiles(folder, "*.yaml") : []).Order(StringComparer.Ordinal))
        {
            var file = $"{Folder}/{Path.GetFileName(path)}";
            JsonNode? root;
            try
            {
                root = YamlJson.Read(File.ReadAllText(path, Encoding.UTF8));
            }
            catch (FormatException ex)
            {
                errors.Add((file, ex.Message));
                continue;
            }

            if (root is not JsonObject top || top["schemaVersion"] is not JsonValue schema || !schema.TryGetValue<int>(out var version) || version != 1
                || (top["kind"] as JsonValue)?.ToString() != "examples"
                || top["examples"] is not JsonArray list)
            {
                errors.Add((file, "must have schemaVersion: 1, kind: examples and a list examples"));
                continue;
            }

            for (var i = 0; i < list.Count; i++)
            {
                ReadOne(file, i, list[i], examples, errors);
            }
        }

        foreach (var twice in examples.GroupBy(example => example.Key, StringComparer.Ordinal).Where(group => group.Count() > 1))
        {
            errors.Add(($"{twice.Last().File}#{twice.Key}.id", "is used by another example"));
        }

        return (examples, errors);
    }

    /// <summary>The YAML of examples in the format of the repo, for <c>promotions export</c>.</summary>
    public static string Write(IEnumerable<ExampleEntry> examples, string? comment = null)
    {
        ArgumentNullException.ThrowIfNull(examples);
        var text = new StringBuilder();
        foreach (var line in (comment ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            text.Append("# ").Append(line.Trim()).Append('\n');
        }

        text.Append("schemaVersion: 1\nkind: examples\nexamples:\n");
        foreach (var example in examples)
        {
            text.Append("  - id: ").Append(example.Key).Append('\n');
            if (example.PromotionId is { } promotion)
            {
                text.Append("    promotionId: ").Append(promotion.ToString("D", CultureInfo.InvariantCulture)).Append('\n');
            }

            text.Append("    question: ").Append(Quoted(example.Question)).Append('\n');
            text.Append("    language: ").Append(example.Language).Append('\n');
            text.Append("    tags: [").Append(string.Join(", ", example.Tags.Select(Quoted))).Append("]\n");
            text.Append("    sql: |-\n");
            foreach (var line in example.Sql.ReplaceLineEndings("\n").Split('\n'))
            {
                text.Append("      ").Append(line.TrimEnd()).Append('\n');
            }
        }

        return text.ToString();
    }

    /// <summary>A text in double quotes, with the escapes of YAML.</summary>
    private static string Quoted(string text)
    {
        var quoted = new StringBuilder("\"");
        foreach (var c in text)
        {
            quoted.Append(c switch
            {
                '"' => "\\\"",
                '\\' => "\\\\",
                '\n' => "\\n",
                '\r' => "\\r",
                '\t' => "\\t",
                _ when char.IsControl(c) => string.Create(CultureInfo.InvariantCulture, $"\\u{(int)c:x4}"),
                _ => c.ToString(),
            });
        }

        return quoted.Append('"').ToString();
    }

    private static void ReadOne(string file, int index, JsonNode? node, List<ExampleEntry> examples, List<(string Field, string Message)> errors)
    {
        var at = string.Create(CultureInfo.InvariantCulture, $"{file}#examples[{index}]");
        if (node is not JsonObject item)
        {
            errors.Add((at, "must be an object with id, question, language and sql"));
            return;
        }

        var key = Text(item, "id");
        if (key is null || !Key().IsMatch(key))
        {
            errors.Add(($"{at}.id", "must be 1-64 characters a-z, 0-9, _ or -, starting with a letter or digit"));
            return;
        }

        var name = $"{file}#{key}";
        var before = errors.Count;
        foreach (var unknown in item.Select(field => field.Key).Where(field => !Fields.Contains(field, StringComparer.Ordinal)))
        {
            errors.Add(($"{name}.{unknown}", "is not a field of an example"));
        }

        var question = Text(item, "question")?.Trim();
        if (string.IsNullOrEmpty(question) || question.Length > MaxQuestion)
        {
            errors.Add(($"{name}.question", string.Create(CultureInfo.InvariantCulture, $"is required, at most {MaxQuestion} characters")));
        }

        var language = Text(item, "language");
        if (language is null || !Languages.Contains(language, StringComparer.Ordinal))
        {
            errors.Add(($"{name}.language", $"must be one of {string.Join(", ", Languages)}"));
        }

        var sql = Text(item, "sql")?.Trim();
        if (string.IsNullOrEmpty(sql) || sql.Length > MaxSql)
        {
            errors.Add(($"{name}.sql", string.Create(CultureInfo.InvariantCulture, $"is required, at most {MaxSql} characters")));
        }

        var tags = new List<string>();
        if (item["tags"] is JsonArray list)
        {
            tags.AddRange(list.Select(tag => (tag as JsonValue)?.ToString()?.Trim() ?? ""));
        }
        else if (item["tags"] is not null)
        {
            errors.Add(($"{name}.tags", "must be a list"));
        }

        if (tags.Count > MaxTags || tags.Exists(tag => tag.Length is 0 or > MaxTag))
        {
            errors.Add(($"{name}.tags", string.Create(CultureInfo.InvariantCulture, $"at most {MaxTags} tags of 1-{MaxTag} characters")));
        }

        Guid? promotion = null;
        if (Text(item, "promotionId") is { } text)
        {
            promotion = Guid.TryParse(text, out var id) ? id : null;
            if (promotion is null)
            {
                errors.Add(($"{name}.promotionId", "must be the id of a promotion"));
            }
        }

        if (errors.Count == before)
        {
            examples.Add(new(key, file, question!, language!, sql!, tags, promotion));
        }
    }

    private static string? Text(JsonObject item, string field) => item[field] is JsonValue value ? value.ToString() : null;

    [GeneratedRegex(@"\A[a-z0-9][a-z0-9_-]{0,63}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Key();
}
