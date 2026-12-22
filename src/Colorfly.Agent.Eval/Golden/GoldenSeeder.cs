using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using Colorfly.Agent.Core.Runs;

namespace Colorfly.Agent.Eval.Golden;

/// <summary>Makes draft questions from a question bank (E14 §3.4, BR-ADM-E14-20). Somebody has to complete each of them.</summary>
public static partial class GoldenSeeder
{
    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>Words in the intent that become a tag.</summary>
    private static readonly string[] Topics = ["activation", "tertiary", "stock", "target", "outstanding", "price", "scheme", "dealer", "model"];

    /// <param name="bankJson">The question bank: an object with <c>questions</c>.</param>
    /// <returns>The YAML with one draft per candidate, and the counts.</returns>
    /// <exception cref="FormatException">The bank cannot be used. The message quotes nothing of it but ids.</exception>
    public static (string Yaml, SeedCounts Counts) Seed(string bankJson)
    {
        ArgumentNullException.ThrowIfNull(bankJson);
        List<BankEntry> entries;
        try
        {
            using var bank = JsonDocument.Parse(bankJson);
            entries = [.. bank.RootElement.GetProperty("questions").EnumerateArray()
                .Where(entry => entry.GetProperty("goldenCandidate").GetBoolean())
                .Select(entry => new BankEntry(
                    Text(entry, "id"), Text(entry, "question"), Text(entry, "language"), Text(entry, "role"), Text(entry, "tier"),
                    Optional(entry, "intent"), Optional(entry, "clarification")))];
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw new FormatException("the file is not a question bank: it needs questions with id, question, language, role, tier and goldenCandidate");
        }

        if (entries.Count == 0)
        {
            throw new FormatException("no golden candidates");
        }

        if (entries.Find(entry => !PortalRoles.IsKnown(entry.Role)) is { } unknown)
        {
            throw new FormatException($"{unknown.Id} has an unknown role");
        }

        var yaml = new StringBuilder("# Drafts from a question bank. Complete each reference, choose the userRef and remove \"draft\". Not for git as it is.\n");
        for (var i = 0; i < entries.Count; i++)
        {
            Append(yaml, entries[i], i + 1);
        }

        return (yaml.ToString(), new(entries.Count, Count(entry => entry.Language), Count(entry => entry.Role)));

        IReadOnlyDictionary<string, int> Count(Func<BankEntry, string> key) =>
            new SortedDictionary<string, int>(entries.GroupBy(key).ToDictionary(group => group.Key, group => group.Count()), StringComparer.Ordinal);
    }

    /// <summary>
    /// Whether git would take the file. The questions of a client must not get into the repository by accident, so the
    /// output has to be somewhere that git ignores.
    /// </summary>
    /// <returns>The problem, or null.</returns>
    public static string? FindGitProblem(string file)
    {
        var path = Path.GetFullPath(file);
        var folder = new DirectoryInfo(Path.GetDirectoryName(path)!);
        while (folder is not null && !Path.Exists(Path.Combine(folder.FullName, ".git")))
        {
            folder = folder.Parent;
        }

        if (folder is null)
        {
            return null;
        }

        try
        {
            using var git = Process.Start(new ProcessStartInfo("git", ["-c", "safe.directory=*", "-C", folder.FullName, "check-ignore", "--quiet", path])
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            })!;
            git.WaitForExit(TimeSpan.FromSeconds(10));
            return git.HasExited && git.ExitCode == 0 ? null : "git does not ignore this file; use eval/golden/<set>/questions/seed.yaml or a folder below .local";
        }
        catch (Win32Exception)
        {
            return "the file is in a git repository, and git cannot be started to check that it is ignored";
        }
    }

    private static void Append(StringBuilder yaml, BankEntry entry, int number)
    {
        var intent = entry.Intent ?? "";
        var outside = entry.Tier.StartsWith("scope", StringComparison.OrdinalIgnoreCase) || intent.Contains("refusal", StringComparison.OrdinalIgnoreCase);
        var unclear = !outside && (intent.Contains("question back", StringComparison.OrdinalIgnoreCase)
            || (entry.Clarification is { Length: > 0 } hint && !hint.StartsWith("none", StringComparison.OrdinalIgnoreCase)));
        var tags = Topics.Where(topic => intent.Contains(topic, StringComparison.OrdinalIgnoreCase)).ToList();
        if (outside)
        {
            tags.Add(GoldenTags.OutOfScope);
        }

        if (unclear)
        {
            tags.Add(GoldenTags.Ambiguous);
        }

        if (entry.Tier.StartsWith("glossary", StringComparison.OrdinalIgnoreCase))
        {
            tags.Add("glossary");
        }

        if (tags.Count == 0)
        {
            tags.Add("untagged");
        }

        var tier = TierNumber().Match(entry.Tier);
        yaml.AppendLine(CultureInfo.InvariantCulture, $"\n- id: GQ-{number:0000}");
        if (SeedId().IsMatch(entry.Id))
        {
            yaml.AppendLine(CultureInfo.InvariantCulture, $"  seedId: {entry.Id}");
        }

        yaml.AppendLine(CultureInfo.InvariantCulture, $"  question: {JsonSerializer.Serialize(entry.Question, Json)}"); // a JSON string is a YAML string
        yaml.AppendLine(CultureInfo.InvariantCulture, $"  language: {entry.Language}");
        yaml.AppendLine(CultureInfo.InvariantCulture, $"  role: {entry.Role}");
        yaml.AppendLine(CultureInfo.InvariantCulture, $"  userRef: {entry.Role}-REF-01");
        yaml.AppendLine(CultureInfo.InvariantCulture, $"  tags: [{string.Join(", ", tags)}]");
        yaml.AppendLine("  draft: true");
        yaml.AppendLine("  expected:");
        yaml.AppendLine(CultureInfo.InvariantCulture, $"    kind: {(outside ? "refusal" : unclear ? "clarification" : "resultSet")}");
        if (!outside && !unclear)
        {
            yaml.AppendLine(CultureInfo.InvariantCulture, $"    tier: {(tier.Success ? tier.Groups[1].Value : "1")}");
        }

        yaml.AppendLine("    reference: TODO");
    }

    private static string Text(JsonElement entry, string name) =>
        entry.GetProperty(name).GetString() is { Length: > 0 } text ? text : throw new JsonException();

    private static string? Optional(JsonElement entry, string name) =>
        entry.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private sealed record BankEntry(string Id, string Question, string Language, string Role, string Tier, string? Intent, string? Clarification);

    [GeneratedRegex(@"^T([123])", RegexOptions.CultureInvariant)]
    private static partial Regex TierNumber();

    [GeneratedRegex(@"^[A-Z]{2}-\d{3}\z", RegexOptions.CultureInvariant)]
    private static partial Regex SeedId();
}

public sealed record SeedCounts(int Questions, IReadOnlyDictionary<string, int> ByLanguage, IReadOnlyDictionary<string, int> ByRole);
