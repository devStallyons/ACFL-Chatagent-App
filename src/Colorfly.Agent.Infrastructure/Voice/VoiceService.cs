using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Security.Cryptography;
using System.Text;
using Colorfly.Agent.Core.Audit;
using Colorfly.Agent.Core.Cost;
using Colorfly.Agent.Core.Runs;
using Colorfly.Agent.Core.Voice;
using Colorfly.Agent.Infrastructure.Tenancy;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Colorfly.Agent.Infrastructure.Voice;

/// <summary>The clock of voice; the tests move it to check the purge and the breaker.</summary>
internal sealed class VoiceClock(TimeProvider system) : TimeProvider
{
    public TimeSpan Offset { get; set; }

    public override long TimestampFrequency => system.TimestampFrequency;

    public override DateTimeOffset GetUtcNow() => system.GetUtcNow() + Offset;

    /// <summary>Moves with <see cref="Offset"/> too, as the breaker measures its open time with timestamps.</summary>
    public override long GetTimestamp() => system.GetTimestamp() + (long)(Offset.TotalSeconds * system.TimestampFrequency);
}

/// <summary>Picks the adapter of <c>Colorfly:Voice:Provider</c> for each call, so a configuration reload switches the vendor (FR-VOX-002).</summary>
internal sealed class SpeechProviders(IEnumerable<ISpeechToText> adapters, IOptionsMonitor<VoiceOptions> options, VoiceEnvironment environment)
{
    private readonly IReadOnlyList<ISpeechToText> all = [.. adapters];

    public string Current => options.CurrentValue.ProviderIn(environment.IsDevelopment);

    /// <summary>The largest list of hints an adapter takes; 0 when none takes hints.</summary>
    public int MaxHints => all.Where(adapter => adapter.Capabilities.SupportsHints).Select(adapter => adapter.Capabilities.MaxHints).DefaultIfEmpty(0).Max();

    /// <summary>The adapter with this id; the last registered wins, so tests can put their own in front. Null when unknown.</summary>
    public ISpeechToText? Find(string providerId) => all.LastOrDefault(adapter => string.Equals(adapter.ProviderId, providerId, StringComparison.OrdinalIgnoreCase));
}

/// <summary>Spans and metrics of speech-to-text (E12 §8): no audio, no text (FR-AUD-005).</summary>
internal sealed class VoiceTelemetry
{
    public const string SourceName = "Colorfly.Agent";

    private static readonly ActivitySource Source = new(SourceName);

    private readonly Counter<long> requests;
    private readonly Histogram<double> latency;
    private readonly Counter<double> audioSeconds;

    public VoiceTelemetry(IMeterFactory meters)
    {
        var meter = meters.Create(new MeterOptions("Colorfly.Agent"));
        requests = meter.CreateCounter<long>("colorfly.stt.requests", "{request}", "Uploads by outcome");
        latency = meter.CreateHistogram<double>("colorfly.stt.latency_ms", "ms", "Time of a transcription");
        audioSeconds = meter.CreateCounter<double>("colorfly.stt.audio_seconds", "s", "Seconds of audio transcribed");
    }

    public static Activity? Start(string provider, string model, string format, int durationMs)
    {
        var span = Source.StartActivity("stt.transcribe");
        span?.SetTag("stt.provider", provider);
        span?.SetTag("stt.model", model);
        span?.SetTag("audio.format", format);
        span?.SetTag("audio.duration_ms", durationMs);
        return span;
    }

    public void Count(Guid tenantId, string provider, string outcome, double latencyMs, double seconds)
    {
        var tenant = new KeyValuePair<string, object?>("tenant_id", tenantId.ToString("D"));
        requests.Add(1, tenant, new("provider", provider), new("outcome", outcome));
        latency.Record(latencyMs, new KeyValuePair<string, object?>("provider", provider), new("outcome", outcome));
        if (seconds > 0)
        {
            audioSeconds.Add(seconds, tenant);
        }
    }
}

/// <summary>
/// UC-VOX-01 from the clip on: checks of BR-VOX-E12-01, the vendor call with its timeouts, retry and breaker
/// (BR-VOX-E12-06), the cleaning of the text, the metadata row and the audit event. It starts no run and no thread
/// (BR-VOX-E12-08) and keeps no audio and no text (BR-VOX-E12-05).
/// </summary>
internal sealed partial class VoiceService(
    SpeechProviders providers,
    VoiceStore store,
    IAuditLog audit,
    VoiceTelemetry telemetry,
    VoiceClock clock,
    IOptionsMonitor<VoiceOptions> options,
    ILogger<VoiceService> logger,
    IUsageRecorder? usage = null) : IVoiceTranscriber
{
    public const string EmptyMessage = "I couldn't hear anything. Please try again or type.";

    private static readonly TimeSpan HintCacheTime = TimeSpan.FromMinutes(10);

    private readonly ConcurrentDictionary<string, CircuitBreaker> breakers = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Guid, (IReadOnlyList<string> Terms, DateTimeOffset Until)> hints = new();

    public bool IsEnabled(TenantUserContext caller)
    {
        ArgumentNullException.ThrowIfNull(caller);
        return options.CurrentValue.Enabled && caller.Tenant.Settings.VoiceEnabled;
    }

    public async Task<VoiceOutcome> TranscribeAsync(TenantUserContext caller, VoiceUpload upload, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(upload);
        var watch = Stopwatch.StartNew();
        var settings = options.CurrentValue;
        var providerId = providers.Current;
        var adapter = providers.Find(providerId);
        var id = Guid.NewGuid();
        var row = new TranscriptionRow(id, providerId, adapter?.ModelId, "Rejected", (int)Math.Min(int.MaxValue, upload.SizeBytes), 0, clock.GetUtcNow())
        {
            ThreadId = upload.ThreadId,
        };

        // BR-VOX-E12-01 and -02: the bytes decide, never the name or the declared type.
        var info = upload.Problem is null ? AudioInspector.Inspect(upload.Audio.Span) : null;
        var problem = upload.Problem ?? ProblemOf(info, settings);
        if (info is not null)
        {
            row = row with { Format = AudioFormats.NameOf(info.Format), DurationMs = (int)info.Duration.TotalMilliseconds };
        }

        if (problem is not null)
        {
            var rejected = row with { ErrorCode = "VALIDATION_FAILED", TotalLatencyMs = Ms(watch.Elapsed) };
            var auditId = await RecordAsync(caller, rejected, "rejected", ct);
            telemetry.Count(caller.TenantId, providerId, "rejected", watch.Elapsed.TotalMilliseconds, 0);
            LogRejected(problem, row.Format ?? "unknown", upload.SizeBytes);
            return new VoiceOutcome(VoiceStatus.Rejected, id, auditId) { Problem = problem, DurationMs = row.DurationMs ?? 0 };
        }

        var durationMs = row.DurationMs!.Value;
        using var span = VoiceTelemetry.Start(providerId, adapter?.ModelId ?? "unknown", row.Format!, durationMs);
        SttResult result;
        try
        {
            if (adapter is null)
            {
                throw new SttException(SttFailure.NotConfigured, "No adapter has this provider id.");
            }

            var terms = adapter.Capabilities.SupportsHints ? await HintsAsync(caller, adapter.Capabilities.MaxHints, ct) : [];
            result = await CallAsync(adapter, upload.Audio, info!, upload.LanguageMode, terms, settings, ct);
        }
        catch (SttException ex)
        {
            span?.SetTag("stt.outcome", "failed");
            var failed = row with { Status = "Failed", ErrorCode = "STT_UNAVAILABLE", TotalLatencyMs = Ms(watch.Elapsed) };
            var auditId = await RecordAsync(caller, failed, "failed", ct);
            telemetry.Count(caller.TenantId, providerId, "failed", watch.Elapsed.TotalMilliseconds, 0);
            LogUnavailable(providerId, ex.Reason);
            await RecordUsageAsync(caller, row.CreatedAt, ct);
            return new VoiceOutcome(VoiceStatus.Unavailable, id, auditId) { DurationMs = durationMs };
        }

        var text = VoiceText.Clean(result.Text);
        var language = LanguageModes.LabelOf(result.LanguageCode) ?? (upload.LanguageMode == LanguageModes.Auto ? null : upload.LanguageMode);
        var codeMix = text.Length > 0 && VoiceText.IsCodeMix(text, result.VendorCodeMix);
        var confidence = result.Confidence is { } c && double.IsFinite(c) ? Math.Clamp(c, 0, 1) : (double?)null;
        var outcome = text.Length == 0 ? "empty" : "ok";
        span?.SetTag("stt.outcome", outcome);
        var done = row with
        {
            Status = text.Length == 0 ? "Empty" : "Ok",
            Language = language,
            CodeMix = codeMix,
            Confidence = confidence,
            TextLength = text.Length,
            TextSha256 = SHA256.HashData(Encoding.UTF8.GetBytes(text)),
            VendorLatencyMs = Ms(result.VendorLatency),
            TotalLatencyMs = Ms(watch.Elapsed),
        };
        var auditId2 = await RecordAsync(caller, done, outcome, ct);
        telemetry.Count(caller.TenantId, providerId, outcome, watch.Elapsed.TotalMilliseconds, durationMs / 1000.0);
        LogTranscribed(providerId, outcome, durationMs, done.TotalLatencyMs);
        await RecordUsageAsync(caller, row.CreatedAt, ct);
        return new VoiceOutcome(VoiceStatus.Transcribed, id, auditId2)
        {
            Text = text,
            Language = language,
            CodeMix = codeMix,
            Confidence = confidence,
            LowConfidence = confidence is { } value && value < settings.LowConfidenceThreshold,
            DurationMs = durationMs,
            Words = result.Words is { Count: > 0 } words ? words : null,
            Message = text.Length == 0 ? EmptyMessage : null,
        };
    }

    /// <summary>BR-VOX-E12-01 on what the header says; null when the clip may go to the vendor.</summary>
    internal static string? ProblemOf(AudioInfo? info, VoiceOptions settings)
    {
        if (info is null || !settings.Formats.Contains(info.Format))
        {
            return AudioProblems.UnsupportedFormat;
        }

        if (info.Duration > TimeSpan.FromSeconds(settings.MaxDurationSeconds) + TimeSpan.FromMilliseconds(settings.DurationToleranceMs))
        {
            return AudioProblems.TooLong;
        }

        return info.Duration < TimeSpan.FromMilliseconds(settings.MinDurationMs) ? AudioProblems.TooShort : null;
    }

    /// <summary>
    /// At most two attempts of up to 8 s each within 10 s; a retry only after a transient failure, 500 ms later. An open
    /// breaker or missing credentials end at once. Each attempt gets its own stream over the same bytes in memory.
    /// </summary>
    /// <exception cref="SttException">The transcription is unavailable.</exception>
    private async Task<SttResult> CallAsync(
        ISpeechToText adapter, ReadOnlyMemory<byte> audio, AudioInfo info, string languageMode, IReadOnlyList<string> terms, VoiceOptions settings, CancellationToken ct)
    {
        var breaker = breakers.GetOrAdd(adapter.ProviderId, _ => new CircuitBreaker(settings.Breaker.Failures, TimeSpan.FromSeconds(settings.Breaker.OpenSeconds), clock));
        using var total = CancellationTokenSource.CreateLinkedTokenSource(ct);
        total.CancelAfter(TimeSpan.FromSeconds(settings.TimeoutSeconds));
        for (var attempt = 1; ; attempt++)
        {
            if (breaker.TryEnter() is not { } permit)
            {
                throw new SttException(SttFailure.Transient, "The breaker is open.");
            }

            SttException failure;
            try
            {
                using var attemptLimit = CancellationTokenSource.CreateLinkedTokenSource(total.Token);
                attemptLimit.CancelAfter(TimeSpan.FromSeconds(settings.AttemptTimeoutSeconds));
                await using var stream = System.Runtime.InteropServices.MemoryMarshal.TryGetArray(audio, out var bytes)
                    ? new MemoryStream(bytes.Array!, bytes.Offset, bytes.Count, writable: false)
                    : new MemoryStream(audio.ToArray(), writable: false);
                var result = await adapter.TranscribeAsync(new SttRequest(stream, info.Format, info.Duration, languageMode, terms), attemptLimit.Token);
                breaker.Succeeded(permit);
                return result;
            }
            catch (SttException ex) when (ex.Failure == SttFailure.NotConfigured)
            {
                breaker.Abandoned(permit);
                throw;
            }
            catch (SttException ex)
            {
                breaker.Failed(permit);
                failure = ex;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                breaker.Failed(permit);
                failure = new SttException(SttFailure.Transient, "The vendor did not answer in time.");
            }

            if (attempt >= 2 || failure.Failure != SttFailure.Transient || total.IsCancellationRequested)
            {
                throw failure;
            }

            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(settings.RetryDelayMs), total.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw failure;
            }
        }
    }

    /// <summary>The vocabulary of the caller's tenant only (BR-VOX-E12-10), cached for 10 minutes. A failure sends no hints.</summary>
    private async Task<IReadOnlyList<string>> HintsAsync(TenantUserContext caller, int max, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        if (hints.TryGetValue(caller.TenantId, out var cached) && cached.Until > now)
        {
            return [.. cached.Terms.Take(max)];
        }

        try
        {
            var terms = await store.ReadHintsAsync(caller.TenantId, ct);
            hints[caller.TenantId] = (terms, now + HintCacheTime);
            return [.. terms.Take(max)];
        }
        catch (RunStoreException)
        {
            return [];
        }
    }

    /// <summary>Row and audit event; a failure here loses the evidence, not the transcript.</summary>
    private async Task<string?> RecordAsync(TenantUserContext caller, TranscriptionRow row, string outcome, CancellationToken ct)
    {
        try
        {
            await store.AddAsync(caller, row, ct);
        }
        catch (RunStoreException ex)
        {
            LogNotStored(ex.Message);
        }

        try
        {
            return await audit.WriteEventAsync(
                new("voice.transcribed", caller.UserId, outcome is "failed" ? AuditOutcome.Failed : outcome is "rejected" ? AuditOutcome.NoOp : AuditOutcome.Succeeded)
                {
                    TenantId = caller.TenantId,
                    Payload = new Dictionary<string, object?>
                    {
                        ["transcriptionId"] = row.Id.ToString("D"),
                        ["provider"] = row.Provider,
                        ["model"] = row.Model,
                        ["format"] = row.Format,
                        ["sizeBytes"] = row.SizeBytes,
                        ["durationMs"] = row.DurationMs,
                        ["outcome"] = outcome,
                        ["errorCode"] = row.ErrorCode,
                        ["threadId"] = row.ThreadId,
                    },
                },
                ct);
        }
        catch (AuditWriteException ex)
        {
            LogNotAudited(ex.GetType().Name);
            return null;
        }
    }

    private async Task RecordUsageAsync(TenantUserContext caller, DateTimeOffset startedAt, CancellationToken ct)
    {
        if (usage is not null)
        {
            await usage.RecordAsync(caller.TenantId, startedAt, ct);
        }
    }

    private static int Ms(TimeSpan time) => (int)Math.Min(int.MaxValue, Math.Round(time.TotalMilliseconds));

    [LoggerMessage(EventId = 12001, EventName = "voice.transcribed", Level = LogLevel.Information, Message = "A clip of {durationMs} ms was transcribed by {provider} in {latencyMs} ms: {outcome}")]
    private partial void LogTranscribed(string provider, string outcome, int durationMs, int latencyMs);

    [LoggerMessage(EventId = 12002, EventName = "voice.rejected", Level = LogLevel.Information, Message = "A clip was refused: {problem} (format {format}, {sizeBytes} bytes)")]
    private partial void LogRejected(string problem, string format, long sizeBytes);

    [LoggerMessage(EventId = 12003, EventName = "voice.unavailable", Level = LogLevel.Warning, Message = "Speech-to-text by {provider} is unavailable: {reason}")]
    private partial void LogUnavailable(string provider, string reason);

    [LoggerMessage(EventId = 12004, EventName = "voice.not_stored", Level = LogLevel.Error, Message = "The metadata of a transcription was not stored: {reason}")]
    private partial void LogNotStored(string reason);

    [LoggerMessage(EventId = 12005, EventName = "voice.not_audited", Level = LogLevel.Error, Message = "The audit event of a transcription was not written: {error}")]
    private partial void LogNotAudited(string error);
}
