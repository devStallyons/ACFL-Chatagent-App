using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Colorfly.Agent.Catalogue;
using Colorfly.Agent.Core.AgentLoop;
using Colorfly.Agent.Core.Answers;
using Colorfly.Agent.Core.Hosting;
using Colorfly.Agent.Core.Tools;
using Colorfly.Agent.Infrastructure.Hosting;
using YamlDotNet.Serialization;
using static Colorfly.Agent.Infrastructure.Hosting.DataFolder;

namespace Colorfly.Agent.Infrastructure.AgentLoop;

/// <summary>Settings <c>Agent:Data</c>.</summary>
public sealed class AgentDataOptions
{
    public const string Section = "Agent:Data";

    /// <summary>
    /// File with the business definitions. Null takes the general default of the repository. The definitions of the client
    /// are confidential and stay outside of it: mount them and set their path.
    /// </summary>
    public string? DefinitionsPath { get; set; }
}

/// <summary>
/// Reads <c>prompts/</c>, <c>tools/</c> and the definitions once and checks them (E05 §7.2). The catalogue part (S3 and the
/// catalogue version) follows the catalogue in use, which a publish can change without a restart (E14 §3.3).
/// </summary>
internal sealed partial class AgentDataFiles : IAgentDataSource
{
    private const string DefaultDefinitions = "catalogue/definitions/agent-knowledge-context.md";
    private const int CanaryLength = 20;
    private static readonly TimeSpan PatternTimeout = TimeSpan.FromMilliseconds(250);

    private readonly DataFolder files;
    private readonly string definitionsPath;
    private readonly IDataFileVersions versions;
    private readonly ICatalogue? catalogue;
    private readonly byte[] canaryKey;
    private readonly bool ownDefinitions;
    private readonly Lazy<AgentData> data;
    private volatile AgentData? withCatalogue;

    /// <param name="dataRoot">Folder with <c>prompts</c>, <c>tools</c> and <c>catalogue</c>.</param>
    /// <param name="options">Where the definitions are.</param>
    /// <param name="versions">Hashes of the folders.</param>
    /// <param name="canarySecret">
    /// Secret all instances share. The canary is derived from it and from the prompt version, so it is new for every
    /// version and is written down nowhere, while the cached prefix is the same on every instance.
    /// </param>
    /// <param name="catalogue">Gives the index of reports and metrics for the prompt.</param>
    public AgentDataFiles(string dataRoot, AgentDataOptions options, IDataFileVersions versions, string canarySecret, ICatalogue? catalogue = null)
    {
        files = new(dataRoot);
        ownDefinitions = !string.IsNullOrWhiteSpace(options.DefinitionsPath);
        definitionsPath = ownDefinitions ? options.DefinitionsPath! : Path.Combine(dataRoot, DefaultDefinitions);
        this.versions = versions;
        this.catalogue = catalogue;
        canaryKey = Encoding.UTF8.GetBytes(canarySecret);
        data = new(Load);
    }

    /// <summary>The files, with the catalogue in use now. A run pins what it gets here (<see cref="Core.Runs.RunContext.PinData"/>).</summary>
    public AgentData Current
    {
        get
        {
            var files = data.Value;
            if (catalogue is null)
            {
                return files;
            }

            var snapshot = catalogue.Current;
            if (withCatalogue is { } known && ReferenceEquals(known.Catalogue, snapshot))
            {
                return known;
            }

            // A published bundle brings its definitions, unless the client's own file is mounted (E06 §5.4, AC-E06-30).
            var definitions = snapshot.IsPublished && !ownDefinitions && snapshot.Definitions is { } bundled ? Comments().Replace(bundled, "").Trim() : files.Definitions;
            var built = files with
            {
                Definitions = definitions,
                CatalogueIndex = snapshot.IndexText,
                CatalogueVersion = snapshot.IsPublished ? snapshot.Version : files.CatalogueVersion,
                Catalogue = snapshot,
            };
            withCatalogue = built;
            return built;
        }
    }

    private AgentData Load()
    {
        var (systemVersion, system) = files.ReadPrompt("prompts/system.md");
        var (summaryVersion, summary) = files.ReadPrompt("prompts/summary.md");
        var promptVersion = $"{systemVersion}+{versions.PromptVersion}";
        var canary = CanaryOf(promptVersion);
        Require("prompts/system.md", system, "{canary}");
        Require("prompts/summary.md", summary, "{max_words}");

        var definitions = ReadFile(definitionsPath, "the business definitions");
        var definitionsHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(definitions)))[..12];
        var (toolsVersion, tools, final) = LoadTools();
        var english = LoadTexts("en");
        return new()
        {
            SystemPrompt = system.Replace("{canary}", canary, StringComparison.Ordinal),
            Definitions = Comments().Replace(definitions, "").Trim(),
            RunContextTemplate = files.Read("prompts/run-context.txt").Trim(),
            SummaryPrompt = summary,
            SummaryPromptVersion = $"{summaryVersion}+{versions.PromptVersion}",
            PromptVersion = promptVersion,
            ToolManifestVersion = $"{toolsVersion}+{versions.ToolsVersion}",
            CatalogueVersion = $"{versions.CatalogueVersion}+{definitionsHash}",
            Canary = canary,
            Guard = LoadGuard("prompts/output-guard.yaml"),
            HinglishWords = files.Read("prompts/hinglish-lexicon.txt").Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Where(line => line[0] != '#').Select(word => word.ToLowerInvariant()).ToHashSet(StringComparer.Ordinal),
            Tools = tools,
            FinalResponseSchema = final,
            FinalResponseWireSchema = ToolSchemas.ToWire(final),
            English = english,
            Hindi = LoadTexts("hi"),
            Hinglish = english with { Notices = LoadNotices("hi-Latn") },
        };
    }

    // ---- Prompts and texts ----

    private LanguageTexts LoadTexts(string language) => new(
        LoadTexts($"prompts/refusals.{language}.yaml", ["loop_limit", "model_safety", "output_guard", "no_figures", "choose"]),
        LoadNotices(language),
        LoadInterpretation(language));

    /// <summary>The line in Hindi also needs the names of the datasets, which are in the file of the notices.</summary>
    private TextTemplates LoadInterpretation(string language)
    {
        var file = $"prompts/interpretation.{language}.yaml";
        LoadTexts(
            file,
            [
                "generated", "filters", "more", "period", "range", "compared", "grouping", "kpi", "kpi_ranking", "year_basis", "scope", "scope_area", "scope_dealer",
                "scope_all", "scope_unresolved", "unit", "and", "data", "dataset", "dataset_own_period", "dataset_unknown", "data_unreadable", "stale", "tier1", "tier2", "tier3",
            ]);
        var texts = files.ReadYaml<Dictionary<string, string>>(file);
        if (language != "en")
        {
            foreach (var (key, text) in files.ReadYaml<Dictionary<string, string>>($"prompts/notices.{language}.yaml")
                .Where(entry => entry.Key.StartsWith(NoticeTexts.DatasetPrefix, StringComparison.Ordinal)))
            {
                texts.TryAdd(key, text);
            }
        }

        return new(file, texts);
    }

    private TextTemplates LoadNotices(string language) => LoadTexts($"prompts/notices.{language}.yaml", NoticeTexts.Keys);

    private TextTemplates LoadTexts(string file, IReadOnlyList<string> keys)
    {
        var texts = new TextTemplates(file, files.ReadYaml<Dictionary<string, string>>(file));
        return keys.FirstOrDefault(key => !texts.Has(key)) is { } missing ? throw Problem(file, $"the text {missing} is missing") : texts;
    }

    private GuardRules LoadGuard(string file)
    {
        var content = files.ReadYaml<GuardFile>(file);
        if (content.Patterns.Count == 0)
        {
            throw Problem(file, "it has no patterns");
        }

        try
        {
            return new(
                [.. content.Patterns.Select(pattern => new GuardPattern(
                    pattern.Key, new Regex(pattern.Value, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, PatternTimeout)))],
                content.InternalHosts);
        }
        catch (ArgumentException)
        {
            throw Problem(file, "a pattern is not a valid regular expression");
        }
    }

    /// <summary>Crockford base32 of an HMAC, 100 bits: nobody can guess it or find the secret from it.</summary>
    private string CanaryOf(string promptVersion)
    {
        const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
        var hash = HMACSHA256.HashData(canaryKey, Encoding.UTF8.GetBytes("colorfly prompt canary " + promptVersion));
        return "CFYC-" + string.Concat(hash.Take(CanaryLength).Select(b => Alphabet[b & 31]));
    }

    private static void Require(string file, string text, string placeholder)
    {
        if (!text.Contains(placeholder, StringComparison.Ordinal))
        {
            throw Problem(file, $"the placeholder {placeholder} is missing");
        }
    }

    // ---- Tools ----

    private (string Version, IReadOnlyList<ToolDefinition> Tools, JsonElement Final) LoadTools()
    {
        const string Manifest = "tools/manifest.yaml";
        var manifest = files.ReadYaml<ManifestFile>(Manifest);
        if (!VersionText().IsMatch(manifest.Version))
        {
            throw Problem(Manifest, "the version must be vMAJOR.MINOR");
        }

        var shared = ReadJson("tools/definitions.json");
        var tools = new List<ToolDefinition>();
        foreach (var entry in manifest.Tools)
        {
            if (!ToolName().IsMatch(entry.Name) || tools.Exists(tool => tool.Name == entry.Name))
            {
                throw Problem(Manifest, "a tool name is missing, wrong or used twice");
            }

            if (!Enum.TryParse<ToolKind>(entry.Kind, ignoreCase: true, out var kind) || string.IsNullOrWhiteSpace(entry.Description))
            {
                throw Problem(Manifest, $"{entry.Name} needs a description and the kind metadata, data, output or control");
            }

            var schema = CompleteSchema($"tools/{entry.Name}.schema.json", shared);
            tools.Add(new(entry.Name, kind, entry.Tier3Only, entry.Strict, entry.Description.Trim(), schema, ToolSchemas.ToWire(schema)));
        }

        // The loop handles exactly this one itself.
        if (tools.Exists(tool => (tool.Kind == ToolKind.Control) != (tool.Name == ToolNames.AskClarification)))
        {
            throw Problem(Manifest, $"{ToolNames.AskClarification} must be the only tool of kind control");
        }

        var final = CompleteSchema("tools/final_response.schema.json", shared);
        var optional = ToolSchemas.CountOptionalFields(final) + tools.Where(tool => tool.Strict).Sum(tool => ToolSchemas.CountOptionalFields(tool.Schema));
        if (optional > ToolSchemas.MaxOptionalFields)
        {
            throw Problem(Manifest, $"the strict tools and the final response have {optional} optional fields; the API allows {ToolSchemas.MaxOptionalFields}");
        }

        return (manifest.Version, tools, final);
    }

    private JsonElement CompleteSchema(string file, JsonElement shared)
    {
        try
        {
            return ToolSchemas.Complete(file, ReadJson(file), shared);
        }
        catch (ToolSchemaException ex)
        {
            throw new InvalidOperationException(ex.Message);
        }
    }

    // ---- Files ----

    private JsonElement ReadJson(string file)
    {
        try
        {
            using var document = JsonDocument.Parse(files.Read(file), new() { AllowDuplicateProperties = false });
            return document.RootElement.Clone();
        }
        catch (JsonException ex)
        {
            throw Problem(file, $"line {ex.LineNumber + 1} is not valid JSON");
        }
    }

    private sealed class ManifestFile
    {
        public string Version { get; set; } = "";

        public List<ManifestTool> Tools { get; set; } = [];
    }

    private sealed class ManifestTool
    {
        public string Name { get; set; } = "";

        public string Kind { get; set; } = "";

        [YamlMember(Alias = "tier3_only", ApplyNamingConventions = false)]
        public bool Tier3Only { get; set; }

        public bool Strict { get; set; }

        public string Description { get; set; } = "";
    }

    private sealed class GuardFile
    {
        public Dictionary<string, string> Patterns { get; set; } = [];

        public List<string> InternalHosts { get; set; } = [];
    }

    [GeneratedRegex(@"\Av\d+\.\d+\z", RegexOptions.CultureInvariant)]
    private static partial Regex VersionText();

    [GeneratedRegex(@"\A[a-z][a-z_]{2,63}\z", RegexOptions.CultureInvariant)]
    private static partial Regex ToolName();

    [GeneratedRegex(@"<!--.*?-->", RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex Comments();
}
