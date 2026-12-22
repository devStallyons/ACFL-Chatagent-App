using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Colorfly.Agent.Catalogue.Model;

namespace Colorfly.Agent.Catalogue.Loading;

/// <summary>Reads the files of one catalogue folder and checks each of them by itself. <see cref="CatalogueRules"/> checks the whole.</summary>
internal sealed class CatalogueReader(string folder, List<Finding> findings)
{
    public const string HeaderFile = "catalogue.yaml";

    /// <summary>The definitions go into every prompt: at most 8,000 tokens of about 4 characters (E06 §5.4).</summary>
    public const string DefinitionsFile = "definitions/agent-knowledge-context.md";

    private const int MaxDefinitions = 32_000;

    private static readonly SchemaChecker Schemas = new();
    private static readonly string[] StopWordFiles = ["stopwords.en.txt", "stopwords.hi.txt", "stopwords.hinglish.txt"];

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) },
    };

    private readonly SortedDictionary<string, string> texts = new(StringComparer.Ordinal);

    /// <summary>Null when a file that everything needs cannot be used.</summary>
    public CatalogueContent? Read()
    {
        var header = ReadOne<CatalogueHeader>(HeaderFile, "catalogue.schema.json");
        var objects = ReadOne<ObjectsFile>("reviewed-objects.yaml", "reviewed-objects.schema.json");
        var joins = ReadOne<JoinsFile>("joins.yaml", "joins.schema.json");
        var intents = ReadOne<IntentMapFile>("intent-map.yaml", "intent-map.schema.json");
        var excluded = ReadOne<AreasFile>("excluded-areas.yaml", "excluded-areas.schema.json");
        var reports = ReadEntries<ReportEntry>("reports", "report.schema.json", entry => entry.Id);
        var metrics = ReadEntries<MetricEntry>("metrics", "metric.schema.json", entry => entry.Id);
        var dimensions = ReadEntries<DimensionEntry>("dimensions", "dimension.schema.json", entry => entry.Id);
        var times = ReadEntries<TimeDimensionEntry>("time", "time-dimension.schema.json", entry => entry.Id);
        var stopWords = StopWordFiles
            .SelectMany(file => (ReadText(file) ?? "").Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            .Where(line => line[0] != '#').ToHashSet(StringComparer.Ordinal);

        // Only their length is checked, but they belong to the version: an answer can depend on them.
        if (ReadText(DefinitionsFile) is { } definitions && Encoding.UTF8.GetByteCount(definitions) > MaxDefinitions)
        {
            findings.Add(new(FindingLevel.Error, DefinitionsFile, "", $"is longer than {MaxDefinitions} bytes"));
        }

        if (header is null || objects is null || joins is null || intents is null || excluded is null)
        {
            return null;
        }

        return new()
        {
            Version = $"{header.Version}+{HashOfTexts()}",
            Semver = header.Version,
            Definitions = texts.GetValueOrDefault(DefinitionsFile),
            Reports = WithoutDrafts(reports),
            Metrics = WithoutDrafts(metrics),
            Dimensions = WithoutDrafts(dimensions),
            TimeDimensions = times,
            Joins = joins.Joins,
            Objects = ByName(objects.Objects),
            Intents = intents,
            ExcludedAreas = excluded.Areas,
            StopWords = stopWords,
        };
    }

    private SortedDictionary<string, T> ReadEntries<T>(string kind, string schema, Func<T, string> idOf)
        where T : class
    {
        var entries = new SortedDictionary<string, T>(StringComparer.Ordinal);
        var path = Path.Combine(folder, kind);
        foreach (var file in (Directory.Exists(path) ? Directory.GetFiles(path, "*.yaml") : []).Order(StringComparer.Ordinal))
        {
            var name = Path.GetFileName(file);
            if (ReadOne<T>($"{kind}/{name}", schema) is not { } entry)
            {
                continue;
            }

            entries[idOf(entry)] = entry;
            if (idOf(entry) + ".yaml" != name)
            {
                findings.Add(new(FindingLevel.Error, idOf(entry), "id", $"the file must have the name of the id, not {kind}/{name}"));
            }
        }

        return entries;
    }

    private T? ReadOne<T>(string file, string schema)
        where T : class
    {
        if (ReadText(file) is not { } text)
        {
            return null;
        }

        JsonNode? content;
        try
        {
            content = YamlJson.Read(text);
        }
        catch (FormatException ex)
        {
            findings.Add(new(FindingLevel.Error, file, "", ex.Message));
            return null;
        }

        var entry = content is JsonObject map && map["id"] is JsonValue id && id.TryGetValue<string>(out var name) ? name : file;
        var problems = Schemas.Check(schema, content);
        findings.AddRange(problems.Select(problem => new Finding(FindingLevel.Error, entry, problem.Path, problem.Message)));
        if (problems.Count > 0)
        {
            return null;
        }

        try
        {
            return content.Deserialize<T>(Json);
        }
        catch (JsonException ex)
        {
            findings.Add(new(FindingLevel.Error, entry, ex.Path ?? "", "cannot be read"));
            return null;
        }
    }

    private string? ReadText(string file)
    {
        try
        {
            // The same text whatever the checkout did to the line ends.
            return texts[file] = File.ReadAllText(Path.Combine(folder, file)).ReplaceLineEndings("\n");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            findings.Add(new(FindingLevel.Error, file, "", "cannot be read"));
            return null;
        }
    }

    /// <summary>First 12 digits of the SHA-256 of all files that were read.</summary>
    private string HashOfTexts()
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var (file, text) in texts)
        {
            hash.AppendData(Encoding.UTF8.GetBytes($"{file}\n{text.Length}\n{text}"));
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset())[..12];
    }

    private Dictionary<string, ReviewedObject> ByName(IReadOnlyList<ReviewedObject> objects)
    {
        var byName = new Dictionary<string, ReviewedObject>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in objects.Where(item => !byName.TryAdd(item.Name, item)))
        {
            findings.Add(new(FindingLevel.Error, "reviewed-objects.yaml", item.Name, "is listed twice"));
        }

        return byName;
    }

    private static SortedDictionary<string, T> WithoutDrafts<T>(SortedDictionary<string, T> entries)
        where T : CatalogueEntry =>
        new(entries.Where(pair => pair.Value.Status != EntryStatus.Draft).ToDictionary(), StringComparer.Ordinal);

    private sealed record ObjectsFile(IReadOnlyList<ReviewedObject> Objects);

    private sealed record JoinsFile(IReadOnlyList<JoinEntry> Joins);

    private sealed record AreasFile(IReadOnlyList<ExcludedArea> Areas);
}
