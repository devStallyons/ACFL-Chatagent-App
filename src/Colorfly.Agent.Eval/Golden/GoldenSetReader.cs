using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Colorfly.Agent.Catalogue.Loading;
using Colorfly.Agent.Core.Runs;

namespace Colorfly.Agent.Eval.Golden;

/// <summary>Reads the files of a golden set (E14 §7.2) and reports everything that is wrong with them.</summary>
public static partial class GoldenSetReader
{
    private const string Todo = "TODO";
    private const int MaxQuestion = 2_000;
    private const int MaxFileBytes = 5_000_000;

    private static readonly string[] Languages = ["en", "hi", "hinglish"];
    private static readonly string[] Kinds = ["resultSet", "clarification", "refusal", "confirmation"];
    private static readonly string[] References = ["sql", "report", "metric", "csv"];
    private static readonly string[] Confirmations = ["delivery", "schedule", "stopSchedule"];

    /// <param name="folder">The folder of the version, with <c>set.yaml</c>.</param>
    /// <returns>The set, or null when a part of it cannot be read; and the mistakes.</returns>
    public static (GoldenSet? Set, IReadOnlyList<GoldenIssue> Issues) Read(string folder)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        var issues = new List<GoldenIssue>();
        var files = ReadFiles(folder, issues);
        if (!files.TryGetValue("set.yaml", out var head))
        {
            issues.Add(new("set.yaml", Directory.Exists(folder) ? "is missing" : $"the folder {folder} does not exist"));
            return (null, issues);
        }

        if (ReadMap("set.yaml", head, issues) is not { } set)
        {
            return (null, issues);
        }

        var name = Path.GetFileName(folder);
        var version = set.Text("setVersion", required: true, max: 40);
        if (version is not null && version != name)
        {
            set.Add("setVersion", $"must be the name of the folder, {name}");
        }

        if (version is not null && !SetName().IsMatch(version))
        {
            set.Add("setVersion", "may only have the characters A-Z a-z 0-9 . _ -");
        }

        var snapshot = set.Text("snapshotId", required: true, max: 64);
        if (snapshot is not null && !SetName().IsMatch(snapshot))
        {
            set.Add("snapshotId", "may only have the characters A-Z a-z 0-9 . _ -"); // it is a part of a file name
        }

        set.Text("catalogueVersionAtAuthoring");
        var asOf = set.Time("defaultAsOf", required: true);
        set.Texts("owners", required: true);
        set.Done();

        var questions = new List<GoldenQuestion>();
        foreach (var (path, text) in files.Where(file => file.Key.StartsWith("questions/", StringComparison.Ordinal)))
        {
            ReadQuestions(path, text, asOf ?? default, files, questions, issues);
        }

        if (questions.Count == 0 && issues.Count == 0)
        {
            issues.Add(new("questions", "there is no question"));
        }

        return version is null || snapshot is null || asOf is null ? (null, issues) : (new(version, snapshot, asOf.Value, HashOf(files), questions), issues);
    }

    /// <summary>The files that belong to the set, by path, in a fixed order.</summary>
    private static SortedDictionary<string, string> ReadFiles(string folder, List<GoldenIssue> issues)
    {
        var files = new SortedDictionary<string, string>(StringComparer.Ordinal);
        IEnumerable<(string Folder, string Pattern)> places = [("", "set.yaml"), ("questions", "*.yaml"), ("reference", "*.sql"), ("expected", "*.csv")];
        foreach (var (place, pattern) in places)
        {
            var directory = new DirectoryInfo(Path.Combine(folder, place));
            foreach (var file in directory.Exists ? directory.EnumerateFiles(pattern) : [])
            {
                var path = place.Length == 0 ? file.Name : $"{place}/{file.Name}";
                try
                {
                    files[path] = file.Length <= MaxFileBytes ? File.ReadAllText(file.FullName).ReplaceLineEndings("\n") : throw new IOException();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    issues.Add(new(path, "cannot be read, or has more than 5 MB"));
                }
            }
        }

        return files;
    }

    private static string HashOf(SortedDictionary<string, string> files)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var (path, text) in files)
        {
            // With the lengths, so that nothing can move between two files unnoticed.
            hash.AppendData(Encoding.UTF8.GetBytes(FormattableString.Invariant($"{path.Length}:{path}{text.Length}:{text}")));
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private static JsonNode? ReadYaml(string path, string text, List<GoldenIssue> issues)
    {
        try
        {
            return YamlJson.Read(text);
        }
        catch (FormatException ex)
        {
            issues.Add(new(path, ex.Message));
            return null;
        }
        catch (ArgumentException)
        {
            issues.Add(new(path, "a field is given twice"));
            return null;
        }
    }

    private static YamlFields? ReadMap(string path, string text, List<GoldenIssue> issues)
    {
        var before = issues.Count;
        if (ReadYaml(path, text, issues) is JsonObject map)
        {
            return new(map, path, issues);
        }

        if (issues.Count == before)
        {
            issues.Add(new(path, "must be a mapping"));
        }

        return null;
    }

    private static void ReadQuestions(
        string path, string text, DateTimeOffset defaultAsOf, SortedDictionary<string, string> files, List<GoldenQuestion> questions, List<GoldenIssue> issues)
    {
        var before = issues.Count;
        if (ReadYaml(path, text, issues) is not JsonArray entries)
        {
            if (issues.Count == before)
            {
                issues.Add(new(path, "must be a list of questions and chains"));
            }

            return;
        }

        for (var i = 0; i < entries.Count; i++)
        {
            var place = FormattableString.Invariant($"{path}, entry {i + 1}");
            if (entries[i] is not JsonObject entry)
            {
                issues.Add(new(place, "must be a question or a chain"));
                continue;
            }

            var fields = new YamlFields(entry, place, issues);
            if (fields.Map("chain") is { } chain)
            {
                ReadChain(chain, defaultAsOf, files, questions);
                fields.Done();
            }
            else if (ReadQuestion(fields, null, defaultAsOf, files) is { } question)
            {
                questions.Add(question);
            }
        }
    }

    private static void ReadChain(YamlFields chain, DateTimeOffset defaultAsOf, SortedDictionary<string, string> files, List<GoldenQuestion> questions)
    {
        var id = chain.Text("id", required: true, max: 40);
        if (id is not null)
        {
            chain.Where = id;
            if (!ChainId().IsMatch(id))
            {
                chain.Add("id", "must look like GC-001");
            }
        }

        var shared = new Shared(
            id ?? "",
            chain.OneOf("language", Languages, required: true) ?? "en",
            chain.Texts("tags"),
            chain.OneOf("role", PortalRoles.All.ToList(), required: true) ?? "",
            chain.Text("userRef", required: true, max: 40) ?? "",
            chain.Time("asOf") ?? defaultAsOf,
            ScopeOf(chain),
            chain.Flag("draft"));
        var steps = chain.List("steps");
        if (steps.Count is < 2 or > 20)
        {
            chain.Add("steps", "must have 2 to 20 entries"); // with one step it is a question
        }

        for (var i = 0; i < steps.Count; i++)
        {
            if (steps[i] is not JsonObject step)
            {
                chain.Add("steps", "must be questions");
                continue;
            }

            if (ReadQuestion(chain.Sub(step), shared with { Step = i + 1 }, defaultAsOf, files) is { } question)
            {
                questions.Add(question);
            }
        }

        chain.Done();
    }

    private static GoldenQuestion? ReadQuestion(YamlFields fields, Shared? chain, DateTimeOffset defaultAsOf, SortedDictionary<string, string> files)
    {
        var id = fields.Text("id", required: true, max: 40);
        if (id is not null)
        {
            fields.Where = id;
            var expected = chain is null ? null : FormattableString.Invariant($"{chain.Id}.{chain.Step}");
            if (expected is null ? !QuestionId().IsMatch(id) : id != expected)
            {
                fields.Add("id", expected is null ? "must look like GQ-0001" : $"must be {expected}");
            }
        }

        var text = fields.Text("question", required: true, max: MaxQuestion);
        var language = chain is null ? fields.OneOf("language", Languages, required: true) : fields.OneOf("language", Languages) ?? chain.Language;
        var tags = fields.Texts("tags", required: chain is null);
        var role = chain?.Role;
        var userRef = chain?.UserRef;
        var asOf = chain?.AsOf ?? defaultAsOf;
        var scope = chain?.TenantScope ?? GoldenQuestion.AllTenants;
        if (chain is null)
        {
            role = fields.OneOf("role", PortalRoles.All.ToList(), required: true);
            userRef = fields.Text("userRef", required: true, max: 40);
            asOf = fields.Time("asOf") ?? defaultAsOf;
            scope = ScopeOf(fields);
        }

        var seed = fields.Text("seedId", max: 10);
        if (seed is not null && !SeedId().IsMatch(seed))
        {
            fields.Add("seedId", "must look like QB-001");
        }

        if (fields.Flag("draft") || chain is { Draft: true })
        {
            fields.Add("draft", "is true: complete the question and remove it");
        }

        fields.Text("notes");
        var expectation = fields.Map("expected", required: true) is { } map ? ReadExpectation(map, files) : null;
        fields.Done();
        return id is null || text is null || language is null || role is null || userRef is null || expectation is null
            ? null
            : new(id, text.Normalize(), language, [.. (chain?.Tags ?? []).Union(tags, StringComparer.Ordinal)], role, userRef, asOf, expectation)
            {
                ChainId = chain?.Id,
                Step = chain?.Step,
                SeedId = seed,
                TenantScope = scope,
            };
    }

    private static string ScopeOf(YamlFields fields)
    {
        if (fields.Node("tenantScope") is null or JsonValue)
        {
            return fields.Text("tenantScope", max: 200) is { } one && one != GoldenQuestion.AllTenants ? one : GoldenQuestion.AllTenants;
        }

        var tenants = fields.Texts("tenantScope");
        if (tenants.Count == 0 || tenants.Any(tenant => tenant.Contains(',', StringComparison.Ordinal)) || tenants.Sum(tenant => tenant.Length + 1) > 200)
        {
            fields.Add("tenantScope", "must be all, or a short list of tenants");
            return GoldenQuestion.AllTenants;
        }

        return string.Join(',', tenants);
    }

    private static Expectation? ReadExpectation(YamlFields fields, SortedDictionary<string, string> files)
    {
        var kindText = fields.OneOf("kind", Kinds, required: true);
        var tier = fields.Number("tier");
        if (tier is < 1 or > 3)
        {
            fields.Add("expected.tier", "must be 1, 2 or 3");
        }

        if (kindText is null)
        {
            return null;
        }

        var kind = (ExpectedKind)Array.IndexOf(Kinds, kindText);
        var reference = fields.Node("reference");
        Reference? read = null;
        if (kind == ExpectedKind.ResultSet)
        {
            if (tier is null)
            {
                fields.Add("expected.tier", "is missing");
            }

            if (reference is JsonValue && reference.ToString().Trim() == Todo)
            {
                fields.Add("expected.reference", "is still TODO");
            }
            else if (fields.Map("reference", required: true) is { } map)
            {
                read = ReadReference(map, files);
            }
        }
        else if (reference is not null || tier is not null)
        {
            fields.Add("expected", $"has a tier or a reference, but {kindText} shows no data");
        }

        var confirmation = fields.OneOf("confirmationKind", Confirmations, required: kind == ExpectedKind.Confirmation);
        var category = fields.Text("refusalCategory", max: 40);
        var compare = new CompareOptions();
        if (fields.Map("compare") is { } options)
        {
            compare = new()
            {
                Ordered = options.Flag("ordered"),
                StrictColumns = options.Flag("strictColumns"),
                NumericTolerance = options.Amount("numericTolerance"),
                KeyColumns = options.Texts("keyColumns"),
            };
            if (compare.NumericTolerance is < 0 or >= 1)
            {
                options.Add("expected.compare.numericTolerance", "must be from 0 to below 1; 0.01 is 1 %");
            }

            options.Done("expected.compare.");
        }

        fields.Done("expected.");
        return new(kind) { Tier = tier, Reference = read, Compare = compare, ConfirmationKind = confirmation, RefusalCategory = category };
    }

    private static Reference? ReadReference(YamlFields fields, SortedDictionary<string, string> files)
    {
        if (fields.OneOf("kind", References, required: true) is not { } kindText)
        {
            return null;
        }

        var kind = (ReferenceKind)Array.IndexOf(References, kindText);
        Reference? result = null;
        switch (kind)
        {
            case ReferenceKind.Sql:
                var sql = fields.Text("sql", max: 20_000);
                if (sql is not null == fields.Has("file"))
                {
                    fields.Add("expected.reference", "needs either sql or file");
                }

                sql ??= FileOf(fields, files, "reference");
                result = sql is null ? null : new(kind) { Sql = sql.Trim() };
                break;
            case ReferenceKind.Csv:
                result = FileOf(fields, files, "expected") is { } csv ? new(kind) { Csv = csv } : null;
                break;
            case ReferenceKind.Metric:
                result = fields.Node("metric") is JsonObject metric ? new(kind) { Arguments = MetricArguments(metric) } : null;
                break;
            default:
                result = fields.Map("report") is { } report ? new(kind) { Arguments = ReportArguments(report) } : null;
                break;
        }

        if (result is null && (kind is ReferenceKind.Metric or ReferenceKind.Report))
        {
            fields.Add($"expected.reference.{kindText}", "is missing");
        }

        fields.Done("expected.reference.");
        return result;
    }

    private static string? FileOf(YamlFields fields, SortedDictionary<string, string> files, string folder)
    {
        if (fields.Text("file", max: 200) is not { } name)
        {
            if (!fields.Has("sql"))
            {
                fields.Add("expected.reference.file", "is missing");
            }

            return null;
        }

        var path = name.StartsWith(folder + "/", StringComparison.Ordinal) ? name : $"{folder}/{name}";
        if (files.TryGetValue(path, out var text))
        {
            return text;
        }

        fields.Add("expected.reference.file", $"names no file in the folder {folder}");
        return null;
    }

    /// <summary>The arguments of <c>query_metric</c>; the lists that are often empty may be left out.</summary>
    private static JsonElement MetricArguments(JsonObject metric)
    {
        var arguments = (JsonObject)metric.DeepClone();
        arguments.TryAdd("dimensions", new JsonArray());
        arguments.TryAdd("filters", new JsonArray());
        arguments.TryAdd("timeGrain", "none");
        return JsonSerializer.SerializeToElement(arguments);
    }

    /// <summary>The arguments of <c>answer_with_report</c>, from <c>{id, params: {name: value}, timeRange}</c>.</summary>
    private static JsonElement ReportArguments(YamlFields report)
    {
        var arguments = new JsonObject { ["reportId"] = report.Text("id", required: true, max: 64) };
        var parameters = new JsonArray();
        if (report.Node("params") is JsonObject named)
        {
            foreach (var (name, value) in named)
            {
                parameters.Add(new JsonObject { ["name"] = name, ["value"] = value?.ToString() });
            }
        }
        else if (report.Has("params"))
        {
            report.Add("expected.reference.report.params", "must be a mapping");
        }

        arguments["parameters"] = parameters;
        if (report.Node("timeRange") is { } range)
        {
            arguments["timeRange"] = range.DeepClone();
        }

        report.Done("expected.reference.report.");
        return JsonSerializer.SerializeToElement(arguments);
    }

    private sealed record Shared(
        string Id, string Language, IReadOnlyList<string> Tags, string Role, string UserRef, DateTimeOffset AsOf, string TenantScope, bool Draft)
    {
        public int Step { get; init; }
    }

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._-]*\z", RegexOptions.CultureInvariant)]
    private static partial Regex SetName();

    [GeneratedRegex(@"^GQ-\d{4}\z", RegexOptions.CultureInvariant)]
    private static partial Regex QuestionId();

    [GeneratedRegex(@"^GC-\d{3}\z", RegexOptions.CultureInvariant)]
    private static partial Regex ChainId();

    [GeneratedRegex(@"^[A-Z]{2}-\d{3}\z", RegexOptions.CultureInvariant)]
    private static partial Regex SeedId();
}
