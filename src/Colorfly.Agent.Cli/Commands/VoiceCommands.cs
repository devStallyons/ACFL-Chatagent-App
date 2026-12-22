using System.CommandLine;
using System.Text.Json;
using Colorfly.Agent.Core.Audit;
using Colorfly.Agent.Core.Queries;
using Colorfly.Agent.Core.Tenancy;
using Colorfly.Agent.Core.Voice;
using Colorfly.Agent.Infrastructure.Catalogues;
using Colorfly.Agent.Infrastructure.Tenancy;
using Colorfly.Agent.Infrastructure.Voice;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Colorfly.Agent.Cli.Commands;

/// <summary>
/// <c>voice bakeoff</c> and <c>voice test</c> (E12 §5.3): the STT providers on a labelled set or one clip. They call the
/// vendors configured under <c>Colorfly:Voice</c>, so they cost money and send audio out: run them only on clips with
/// consent [DR-0143]. <c>voice vocabulary refresh</c> builds the vocabulary hints of a tenant from its own data (FR-VOX-004)
/// and sends nothing to a vendor.
/// </summary>
internal static class VoiceCommands
{
    /// <summary>A manifest or clip that cannot be used (E12 §5.3).</summary>
    private const int ManifestInvalid = 2;

    /// <summary>No provider answered a single clip.</summary>
    private const int NoProvider = 3;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private static readonly JsonSerializerOptions Compact = new(JsonSerializerDefaults.Web);

    public static Command Create()
    {
        var bakeoff = new Command("bakeoff", "Every clip of a labelled set through each provider: WER, entity-token error rate, latency, failures, cost");
        bakeoff.Add(new Option<string>("--set") { Description = "Folder with manifest.jsonl and the clips (eval/voice/vYYYYMMDD)", HelpName = "dir", Required = true });
        bakeoff.Add(new Option<string>("--providers") { Description = "Comma-separated: sarvam, azure, openaicompatible, fake (default: sarvam,azure)", HelpName = "list" });
        bakeoff.Add(new Option<string>("--tenant") { Description = "Take the vocabulary hints of this tenant (tn_...)", HelpName = "identifier" });
        var hints = new Option<string>("--hints") { Description = "on, off or both", DefaultValueFactory = _ => "on" };
        hints.AcceptOnlyFromAmong("on", "off", "both");
        bakeoff.Add(hints);
        bakeoff.Add(new Option<int>("--concurrency") { Description = "Clips at the same time, 1-8", DefaultValueFactory = _ => 4 });
        bakeoff.Add(new Option<string>("--out") { Description = "Folder of the reports", HelpName = "dir", DefaultValueFactory = _ => "reports" });
        bakeoff.SetAction((result, ct) => RunAsync(result, services => BakeoffAsync(services, result, ct)));

        var test = new Command("test", "One clip through one provider; prints the transcript as JSON");
        test.Add(new Option<string>("--file") { Description = "The clip", HelpName = "path", Required = true });
        test.Add(new Option<string>("--provider") { Description = "sarvam, azure, openaicompatible or fake (default: the configured one)" });
        var language = new Option<string>("--language") { Description = "auto, en-IN or hi-IN", DefaultValueFactory = _ => LanguageModes.Auto };
        language.AcceptOnlyFromAmong([.. LanguageModes.All]);
        test.Add(language);
        test.SetAction((result, ct) => RunAsync(result, services => TestAsync(services, result, ct)));

        var refresh = new Command("refresh", "Builds a new version of the vocabulary hints from the names of the voiceHint dimensions (UC-VOX-03)");
        refresh.Add(new Option<string>("--tenant") { Description = "Only this tenant (tn_...)", HelpName = "identifier" });
        refresh.Add(new Option<bool>("--all") { Description = "Every enabled tenant with voice on" });
        refresh.SetAction((result, ct) => RunAsync(result, services => RefreshAsync(services, result, ct)));
        var vocabulary = new Command("vocabulary", "Vocabulary hints of a tenant (FR-VOX-004)") { refresh };

        return new Command("voice", "Speech-to-text vendors (E12)") { bakeoff, test, vocabulary };
    }

    /// <summary>Exit 4 when a tenant database cannot be read; the previous list of that tenant stays (UC-VOX-03 2a).</summary>
    private static async Task<int> RefreshAsync(IServiceProvider services, ParseResult result, CancellationToken ct)
    {
        var stdout = result.InvocationConfiguration.Output;
        var stderr = result.InvocationConfiguration.Error;
        var identifier = result.GetValue<string>("--tenant");
        var all = result.GetValue<bool>("--all");
        if (identifier is null == !all)
        {
            await stderr.WriteLineAsync("VALIDATION_FAILED: --tenant: give either --tenant or --all.");
            return ExitCodes.ValidationFailed;
        }

        var loader = services.GetRequiredService<TenantLoader>();
        IReadOnlyList<TenantContext> tenants = all ? [.. loader.LoadEnabled().Where(tenant => tenant.Settings.VoiceEnabled)] : [loader.Load(identifier!)];
        var catalogue = await services.GetRequiredService<CatalogueSource>().RefreshAsync(ct);
        var refresher = services.GetRequiredService<VocabularyRefresher>();
        var code = ExitCodes.Ok;
        foreach (var tenant in tenants)
        {
            try
            {
                var done = await refresher.RefreshAsync(tenant, catalogue, ct);
                await stdout.WriteLineAsync(JsonSerializer.Serialize(
                    new
                    {
                        tenant = tenant.Identifier,
                        version = done.Version,
                        termCount = done.TermCount,
                        sha256 = Convert.ToHexStringLower(done.Sha256),
                        dimensions = done.Dimensions,
                    },
                    Compact));
            }
            catch (Exception ex) when (ex is TenantDbUnavailableException or QueryFailedException)
            {
                var reason = ex is TenantDbUnavailableException unavailable ? $"{TenantDbUnavailableException.ErrorCode}: {unavailable.Reason}" : "QUERY_FAILED: a view could not be read";
                await stderr.WriteLineAsync($"WARNING {reason}. The previous vocabulary of {tenant.Identifier} stays in use.");
                code = ExitCodes.TestFailed;
            }
        }

        return code;
    }

    private static async Task<int> BakeoffAsync(IServiceProvider services, ParseResult result, CancellationToken ct)
    {
        var stdout = result.InvocationConfiguration.Output;
        var stderr = result.InvocationConfiguration.Error;
        var concurrency = result.GetValue<int>("--concurrency");
        if (concurrency is < 1 or > 8)
        {
            await stderr.WriteLineAsync("VALIDATION_FAILED: --concurrency: must be from 1 to 8.");
            return ExitCodes.ValidationFailed;
        }

        var providers = (result.GetValue<string>("--providers") ?? "sarvam,azure")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(p => p.ToLowerInvariant()).Distinct().ToList();
        var known = services.GetRequiredService<SpeechProviders>();
        if (providers.Count == 0 || providers.Any(p => known.Find(p) is null))
        {
            await stderr.WriteLineAsync("VALIDATION_FAILED: --providers: must name sarvam, azure, openaicompatible or fake.");
            return ExitCodes.ValidationFailed;
        }

        IReadOnlyList<string> terms = [];
        if (result.GetValue<string>("--tenant") is { } identifier)
        {
            var tenant = services.GetRequiredService<TenantLoader>().Load(identifier);
            terms = await services.GetRequiredService<VoiceStore>().ReadHintsAsync(tenant.TenantId, ct);
        }

        var modes = result.GetValue<string>("--hints") switch { "off" => new[] { false }, "both" => [true, false], _ => [true] };
        var set = result.GetValue<string>("--set")!;
        BakeoffReport report;
        try
        {
            report = await services.GetRequiredService<VoiceBakeoff>().RunAsync(
                new(set, providers, terms, modes, concurrency, result.GetValue<string>("--out")!), ct);
        }
        catch (BakeoffManifestException ex)
        {
            foreach (var problem in ex.Problems)
            {
                await stderr.WriteLineAsync($"MANIFEST_INVALID: {problem}");
            }

            return ManifestInvalid;
        }

        await services.GetRequiredService<IAuditLog>().WriteEventAsync(
            new("voice.bakeoff.run", Environment.UserName, report.NoProviderReachable ? AuditOutcome.Failed : AuditOutcome.Succeeded)
            {
                Payload = new Dictionary<string, object?>
                {
                    ["setVersion"] = report.SetVersion,
                    ["manifestSha256"] = report.ManifestSha256,
                    ["providers"] = string.Join(',', providers),
                    ["clips"] = report.Results.Select(r => r.ClipId).Distinct().Count(),
                },
            },
            ct);
        await stdout.WriteAsync(VoiceBakeoff.Table(report.Scores));
        await stdout.WriteLineAsync($"Reports: {report.MarkdownPath} and {report.JsonPath}");
        return report.NoProviderReachable ? NoProvider : ExitCodes.Ok;
    }

    private static async Task<int> TestAsync(IServiceProvider services, ParseResult result, CancellationToken ct)
    {
        var stderr = result.InvocationConfiguration.Error;
        var providers = services.GetRequiredService<SpeechProviders>();
        var providerId = result.GetValue<string>("--provider")?.ToLowerInvariant() ?? providers.Current;
        if (providers.Find(providerId) is not { } adapter)
        {
            await stderr.WriteLineAsync("VALIDATION_FAILED: --provider: must be sarvam, azure, openaicompatible or fake.");
            return ExitCodes.ValidationFailed;
        }

        var bytes = await File.ReadAllBytesAsync(result.GetValue<string>("--file")!, ct);
        var settings = services.GetRequiredService<IOptionsMonitor<VoiceOptions>>().CurrentValue;
        var info = AudioInspector.Inspect(bytes);
        if ((bytes.Length > settings.MaxBytes ? AudioProblems.TooLarge : VoiceService.ProblemOf(info, settings)) is { } problem)
        {
            await stderr.WriteLineAsync($"VALIDATION_FAILED: --file: {problem}.");
            return ExitCodes.ValidationFailed;
        }

        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(settings.TimeoutSeconds));
            await using var stream = new MemoryStream(bytes, writable: false);
            var answer = await adapter.TranscribeAsync(new(stream, info!.Format, info.Duration, result.GetValue<string>("--language")!, []), limit.Token);
            var text = VoiceText.Clean(answer.Text);
            await result.InvocationConfiguration.Output.WriteLineAsync(JsonSerializer.Serialize(
                new
                {
                    provider = adapter.ProviderId,
                    model = adapter.ModelId,
                    text,
                    language = LanguageModes.LabelOf(answer.LanguageCode),
                    codeMix = text.Length > 0 && VoiceText.IsCodeMix(text, answer.VendorCodeMix),
                    confidence = answer.Confidence,
                    durationMs = (int)info.Duration.TotalMilliseconds,
                    latencyMs = (int)answer.VendorLatency.TotalMilliseconds,
                },
                Json));
            return ExitCodes.Ok;
        }
        catch (SttException ex)
        {
            await stderr.WriteLineAsync($"STT_UNAVAILABLE: {ex.Reason}");
            return NoProvider;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            await stderr.WriteLineAsync("STT_UNAVAILABLE: timeout");
            return NoProvider;
        }
    }

    private static Task<int> RunAsync(ParseResult result, Func<IServiceProvider, Task<int>> action) =>
        CliServices.RunAsync(result.InvocationConfiguration.Error, action, services =>
        {
            var configuration = CliServices.Configuration();
            services.AddVoiceProviders(configuration, Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT") ?? Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT"));
            services.AddSingleton<VoiceBakeoff>();
            services.AddSingleton<VocabularyRefresher>();
        });
}
