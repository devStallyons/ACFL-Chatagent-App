using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Colorfly.Agent.Core.Voice;
using Microsoft.Extensions.Options;

namespace Colorfly.Agent.Infrastructure.Voice;

/// <summary>One line of <c>manifest.jsonl</c> (E12 §7.2).</summary>
internal sealed record BakeoffClip(string Id, string File, string Language, string Reference, IReadOnlyList<string> Entities, string? Speaker, string? Noise, string? ConsentRef);

/// <summary>A manifest that cannot be run: exit 2 of <c>voice bakeoff</c>.</summary>
internal sealed class BakeoffManifestException(IReadOnlyList<string> problems) : Exception(string.Join(Environment.NewLine, problems))
{
    public IReadOnlyList<string> Problems { get; } = problems;
}

/// <param name="SetDirectory">The labelled set: <c>manifest.jsonl</c> and the clips.</param>
/// <param name="Providers">Provider ids, as in <c>Colorfly:Voice:Provider</c>.</param>
/// <param name="Hints">The tenant's vocabulary; empty without <c>--tenant</c>.</param>
/// <param name="HintModes"><c>true</c> with hints, <c>false</c> without; both for <c>--hints both</c>.</param>
/// <param name="Concurrency">Clips at the same time, 1-8.</param>
/// <param name="OutDirectory">Where the reports go.</param>
internal sealed record BakeoffRequest(string SetDirectory, IReadOnlyList<string> Providers, IReadOnlyList<string> Hints, IReadOnlyList<bool> HintModes, int Concurrency, string OutDirectory);

/// <summary>The scores of one provider with or without hints; <c>Hints</c> null (n/a) for a provider that takes none.</summary>
internal sealed record BakeoffScore(
    string Provider,
    string Model,
    bool? Hints,
    int Clips,
    int Failures,
    double FailureRate,
    double? Wer,
    double? WerEnglish,
    double? WerHindi,
    double? WerHinglish,
    double? Eter,
    int? LatencyP50Ms,
    int? LatencyP95Ms,
    double? HinglishCodeMixRate,
    decimal EstimatedCostInr);

/// <summary>What the harness found for one clip.</summary>
internal sealed record BakeoffResult(
    string ClipId, string Provider, bool? Hints, string Language, double AudioSeconds, string? Text, string? DetectedLanguage, bool CodeMix, int LatencyMs, string? Error, double? Wer, int EntitiesMissed, int Entities);

internal sealed record BakeoffReport(string SetVersion, string ManifestSha256, string HintListSha256, DateTimeOffset CreatedAt, IReadOnlyList<BakeoffScore> Scores, IReadOnlyList<BakeoffResult> Results)
{
    public string? MarkdownPath { get; init; }

    public string? JsonPath { get; init; }

    /// <summary>True when every call of every provider failed: exit 3.</summary>
    public bool NoProviderReachable => Results.Count > 0 && Results.All(result => result.Error is not null);
}

/// <summary>
/// The STT bake-off (UC-VOX-04, FR-VOX-008): every clip of a labelled set through each provider, scored with WER and
/// entity-token error rate per language (BR-VOX-E12-09), latency p50/p95, failure rate and estimated cost. Writes
/// <c>voice-bakeoff-&lt;utc&gt;.md</c> and <c>.json</c>. Each call is one attempt with the attempt timeout, so the
/// numbers are those of the vendor alone.
/// </summary>
internal sealed class VoiceBakeoff(SpeechProviders providers, IOptionsMonitor<VoiceOptions> options, TimeProvider time)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    /// <exception cref="BakeoffManifestException">The manifest or a clip is not valid.</exception>
    public static IReadOnlyList<BakeoffClip> ReadManifest(string setDirectory, VoiceOptions settings, out string manifestSha256)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var path = Path.Combine(setDirectory, "manifest.jsonl");
        if (!File.Exists(path))
        {
            throw new BakeoffManifestException(["manifest.jsonl is missing."]);
        }

        var bytes = File.ReadAllBytes(path);
        manifestSha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
        var problems = new List<string>();
        var clips = new List<BakeoffClip>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var root = Path.GetFullPath(setDirectory) + Path.DirectorySeparatorChar;
        var bom = bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? Encoding.UTF8.Preamble.Length : 0; // as an editor on Windows saves it
        var lines = Encoding.UTF8.GetString(bytes, bom, bytes.Length - bom).Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            if (line.Length == 0)
            {
                continue;
            }

            var at = string.Create(CultureInfo.InvariantCulture, $"line {i + 1}");
            JsonObject? item;
            try
            {
                item = JsonNode.Parse(line) as JsonObject;
            }
            catch (JsonException)
            {
                item = null;
            }

            if (item is null)
            {
                problems.Add($"{at}: not a JSON object.");
                continue;
            }

            var id = Text(item["id"]);
            var file = Text(item["file"]);
            var language = Text(item["language"]);
            var reference = Text(item["reference"]);
            var entities = item["entities"] as JsonArray;
            if (string.IsNullOrWhiteSpace(id) || !ids.Add(id))
            {
                problems.Add($"{at}: id is missing or not unique.");
            }

            if (language is not (LanguageModes.English or LanguageModes.Hindi or "hinglish"))
            {
                problems.Add($"{at}: language must be en-IN, hi-IN or hinglish.");
            }

            if (string.IsNullOrWhiteSpace(reference))
            {
                problems.Add($"{at}: reference is missing.");
            }

            if (entities is null || entities.Any(entity => Text(entity) is null))
            {
                problems.Add($"{at}: entities must be an array of strings (it may be empty).");
            }

            var full = file is { Length: > 0 } ? Path.GetFullPath(Path.Combine(setDirectory, file)) : null;
            if (full is null || !full.StartsWith(root, StringComparison.Ordinal) || !File.Exists(full))
            {
                problems.Add($"{at}: file is missing or outside the set.");
            }
            else if ((new FileInfo(full).Length > settings.MaxBytes ? AudioProblems.TooLarge : VoiceService.ProblemOf(AudioInspector.Inspect(File.ReadAllBytes(full)), settings)) is { } problem)
            {
                problems.Add($"{at}: the clip is refused: {problem}.");
            }

            clips.Add(new(
                id ?? "", file ?? "", language ?? "", reference ?? "", [.. (entities ?? []).Select(Text).OfType<string>()],
                Text(item["speaker"]), Text(item["noise"]), Text(item["consentRef"])));
        }

        if (clips.Count == 0 && problems.Count == 0)
        {
            problems.Add("The manifest has no clips.");
        }

        return problems.Count > 0 ? throw new BakeoffManifestException(problems) : clips;
    }

    public async Task<BakeoffReport> RunAsync(BakeoffRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var settings = options.CurrentValue;
        var clips = ReadManifest(request.SetDirectory, settings, out var manifestSha);
        var results = new ConcurrentBag<BakeoffResult>();
        var scores = new List<BakeoffScore>();
        foreach (var providerId in request.Providers)
        {
            var adapter = providers.Find(providerId);

            // A provider without hint support runs once, marked n/a: a run "with hints" would send none (TC-VOX-026).
            IReadOnlyList<bool?> modes = adapter?.Capabilities.SupportsHints == true ? [.. request.HintModes.Distinct().Select(mode => (bool?)mode)] : [null];
            foreach (var withHints in modes)
            {
                var hints = withHints == true ? request.Hints.Take(adapter!.Capabilities.MaxHints).ToList() : [];
                var run = new ConcurrentBag<BakeoffResult>();
                await Parallel.ForEachAsync(
                    clips,
                    new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(request.Concurrency, 1, 8), CancellationToken = ct },
                    async (clip, token) => run.Add(await TranscribeAsync(adapter, providerId, withHints, clip, request.SetDirectory, hints, settings, token)));
                foreach (var result in run)
                {
                    results.Add(result);
                }

                scores.Add(Score(providerId, adapter?.ModelId ?? "unknown", withHints, clips, [.. run], PriceOf(providerId, settings)));
            }
        }

        var hintSha = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', request.Hints))));
        var report = new BakeoffReport(
            new DirectoryInfo(request.SetDirectory).Name, manifestSha, hintSha, time.GetUtcNow(), scores,
            [.. results.OrderBy(r => r.Provider, StringComparer.Ordinal).ThenBy(r => r.Hints).ThenBy(r => r.ClipId, StringComparer.Ordinal)]);
        Directory.CreateDirectory(request.OutDirectory);
        var stamp = report.CreatedAt.UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        var json = Path.Combine(request.OutDirectory, $"voice-bakeoff-{stamp}.json");
        var markdown = Path.Combine(request.OutDirectory, $"voice-bakeoff-{stamp}.md");
        await File.WriteAllTextAsync(json, JsonSerializer.Serialize(report, Json), ct);
        await File.WriteAllTextAsync(markdown, Markdown(report), ct);
        return report with { JsonPath = json, MarkdownPath = markdown };
    }

    /// <summary>The summary table of the console and the report.</summary>
    public static string Table(IReadOnlyList<BakeoffScore> scores)
    {
        ArgumentNullException.ThrowIfNull(scores);
        var text = new StringBuilder();
        text.AppendLine("| Provider | Model | Hints | Clips | Failures | WER all | WER en-IN | WER hi-IN | WER hinglish | ETER | p50 ms | p95 ms | Hinglish code-mix | Est. cost INR |");
        text.AppendLine("|---|---|---|---|---|---|---|---|---|---|---|---|---|---|");
        foreach (var s in scores)
        {
            text.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"| {s.Provider} | {s.Model} | {HintsOf(s.Hints)} | {s.Clips} | {s.Failures} ({s.FailureRate:P0}) | {Rate(s.Wer)} | {Rate(s.WerEnglish)} | {Rate(s.WerHindi)} | {Rate(s.WerHinglish)} | {Rate(s.Eter)} | {s.LatencyP50Ms?.ToString(CultureInfo.InvariantCulture) ?? "-"} | {s.LatencyP95Ms?.ToString(CultureInfo.InvariantCulture) ?? "-"} | {Rate(s.HinglishCodeMixRate)} | {s.EstimatedCostInr:0.00} |"));
        }

        return text.ToString();
    }

    internal static BakeoffScore Score(string provider, string model, bool? hints, IReadOnlyList<BakeoffClip> clips, IReadOnlyList<BakeoffResult> results, decimal pricePerMinute)
    {
        var ok = results.Where(r => r.Error is null).ToList();
        var byId = clips.ToDictionary(c => c.Id, StringComparer.Ordinal);
        double? Wer(Func<BakeoffResult, bool> which)
        {
            var chosen = ok.Where(which).ToList();
            var words = chosen.Sum(r => TranscriptScoring.Normalise(byId[r.ClipId].Reference).Count);
            return words == 0 ? null : (double)chosen.Sum(r => TranscriptScoring.EditDistance(TranscriptScoring.Normalise(byId[r.ClipId].Reference), TranscriptScoring.Normalise(r.Text))) / words;
        }

        var entities = ok.Sum(r => r.Entities);
        var latencies = ok.Select(r => r.LatencyMs).Order().ToList();
        var hinglish = ok.Where(r => r.Language == "hinglish").ToList();
        var minutes = ok.Sum(r => r.AudioSeconds) / 60;
        return new(
            provider,
            model,
            hints,
            results.Count,
            results.Count - ok.Count,
            results.Count == 0 ? 0 : (double)(results.Count - ok.Count) / results.Count,
            Wer(_ => true),
            Wer(r => r.Language == LanguageModes.English),
            Wer(r => r.Language == LanguageModes.Hindi),
            Wer(r => r.Language == "hinglish"),
            entities == 0 ? null : (double)ok.Sum(r => r.EntitiesMissed) / entities,
            Percentile(latencies, 0.50),
            Percentile(latencies, 0.95),
            hinglish.Count == 0 ? null : (double)hinglish.Count(r => r.CodeMix) / hinglish.Count,
            decimal.Round((decimal)minutes * pricePerMinute, 2));
    }

    private static async Task<BakeoffResult> TranscribeAsync(
        ISpeechToText? adapter, string providerId, bool? withHints, BakeoffClip clip, string setDirectory, IReadOnlyList<string> hints, VoiceOptions settings, CancellationToken ct)
    {
        var bytes = await File.ReadAllBytesAsync(Path.Combine(setDirectory, clip.File), ct);
        var info = AudioInspector.Inspect(bytes)!; // checked with the manifest
        var seconds = info.Duration.TotalSeconds;
        var watch = Stopwatch.StartNew();
        try
        {
            if (adapter is null)
            {
                throw new SttException(SttFailure.NotConfigured, "Unknown provider.");
            }

            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(settings.AttemptTimeoutSeconds));
            await using var stream = new MemoryStream(bytes, writable: false);
            var result = await adapter.TranscribeAsync(new SttRequest(stream, info.Format, info.Duration, LanguageModes.Auto, hints), limit.Token);
            var text = VoiceText.Clean(result.Text);
            var (missed, total) = TranscriptScoring.EntityMisses(clip.Entities, text);
            return new(
                clip.Id, providerId, withHints, clip.Language, seconds, text, LanguageModes.LabelOf(result.LanguageCode), text.Length > 0 && VoiceText.IsCodeMix(text, result.VendorCodeMix),
                (int)watch.ElapsedMilliseconds, null, TranscriptScoring.WordErrorRate(clip.Reference, text), missed, total);
        }
        catch (SttException ex)
        {
            return new(clip.Id, providerId, withHints, clip.Language, seconds, null, null, false, (int)watch.ElapsedMilliseconds, ex.Reason, null, 0, 0);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new(clip.Id, providerId, withHints, clip.Language, seconds, null, null, false, (int)watch.ElapsedMilliseconds, "timeout", null, 0, 0);
        }
    }

    private static decimal PriceOf(string providerId, VoiceOptions settings) => providerId switch
    {
        SpeechProviderIds.Sarvam => settings.Sarvam.PricePerMinute,
        SpeechProviderIds.Azure => settings.Azure.PricePerMinute,
        _ => 0,
    };

    private static int? Percentile(List<int> sorted, double share) =>
        sorted.Count == 0 ? null : sorted[Math.Clamp((int)Math.Ceiling(share * sorted.Count) - 1, 0, sorted.Count - 1)];

    private static string HintsOf(bool? hints) => hints switch { true => "on", false => "off", null => "n/a" };

    private static string Rate(double? value) => value is { } rate ? rate.ToString("0.000", CultureInfo.InvariantCulture) : "-";

    private static string? Text(JsonNode? node) => node?.GetValueKind() == JsonValueKind.String ? node.GetValue<string>() : null;

    private static string Markdown(BakeoffReport report)
    {
        var text = new StringBuilder();
        text.AppendLine("# Voice bake-off");
        text.AppendLine();
        text.AppendLine(string.Create(CultureInfo.InvariantCulture, $"Set `{report.SetVersion}`, manifest SHA-256 `{report.ManifestSha256}`, hint list SHA-256 `{report.HintListSha256}`, {report.CreatedAt:yyyy-MM-dd HH:mm:ss} UTC."));
        text.AppendLine();
        text.Append(Table(report.Scores));
        text.AppendLine();
        text.AppendLine("WER = (S + D + I) / N over the reference words of each group; ETER = entity tokens of the reference not found exactly. Failed clips count in the failure rate only.");
        text.AppendLine();
        text.AppendLine("| Clip | Provider | Hints | Language | Detected | Code-mix | ms | Error | WER | Entities missed |");
        text.AppendLine("|---|---|---|---|---|---|---|---|---|---|");
        foreach (var r in report.Results)
        {
            text.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"| {r.ClipId} | {r.Provider} | {HintsOf(r.Hints)} | {r.Language} | {r.DetectedLanguage ?? "-"} | {r.CodeMix} | {r.LatencyMs} | {r.Error ?? ""} | {Rate(r.Wer)} | {r.EntitiesMissed}/{r.Entities} |"));
        }

        return text.ToString();
    }
}
