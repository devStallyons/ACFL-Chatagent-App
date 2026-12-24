using System.Diagnostics;
using System.Runtime.CompilerServices;
using Colorfly.Agent.Core.AgentLoop;
using Colorfly.Agent.Core.Llm;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Colorfly.Agent.Infrastructure.Llm;

/// <summary>
/// Repeats failed calls within the limits, stops them during an outage, and records every call in <c>app.llm_call</c>, a
/// span and the log (E05 §4.2, §8). None of the three gets a text.
/// </summary>
internal sealed partial class ResilientChatClient(
    IChatClient inner, LlmOptions settings, LlmBreaker breaker, ILlmCallStore store, TimeProvider time, ILogger<ResilientChatClient> logger)
    : DelegatingChatClient(inner)
{
    private static readonly TimeSpan MaxPause = TimeSpan.FromSeconds(8);

    /// <summary>For the record of a call.</summary>
    private static readonly TimeSpan RecordTime = TimeSpan.FromSeconds(5);

    /// <summary>The same after a cancellation: the run has to end within 2 seconds.</summary>
    private static readonly TimeSpan CancelledRecordTime = TimeSpan.FromSeconds(1);

    /// <exception cref="LlmException">The call failed, also after the retries.</exception>
    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var call = LlmCall.Of(options);
        var startedAt = time.GetUtcNow();
        var start = time.GetTimestamp();
        var state = new CallState();
        using var span = StartSpan(call);
        try
        {
            return await EnterAsync(messages.ToList(), options!, call, state, cancellationToken);
        }
        catch (LlmException ex)
        {
            state.Error = ex.ErrorType;
            if (ex.Retryable || ex.ErrorType == LlmException.BreakerOpen)
            {
                LogFailed(call.Run.RunId, ex.ErrorType, state.Attempts);
            }
            else
            {
                LogRefused(call.Run.RunId, ex.ErrorType);
            }

            throw;
        }
        catch (OperationCanceledException)
        {
            state.Error = "cancelled";
            throw;
        }
        catch (Exception)
        {
            state.Error = "internal";
            throw;
        }
        finally
        {
            EndSpan(span, call, state);
            await RecordAsync(
                new(call, settings.Route, call.Model ?? settings.ModelInUse, state.Attempts, state.Error, startedAt, time.GetElapsedTime(start)), cancellationToken);
        }
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        foreach (var update in (await GetResponseAsync(messages, options, cancellationToken)).ToChatResponseUpdates())
        {
            yield return update;
        }
    }

    private async Task<ChatResponse> EnterAsync(
        List<ChatMessage> messages, ChatOptions options, LlmCall call, CallState state, CancellationToken ct)
    {
        var entry = breaker.TryEnter() ?? throw new LlmException(LlmFailure.Unavailable, LlmException.BreakerOpen, retryable: false);
        bool? works = null;
        try
        {
            var response = await RetryAsync(messages, options, call, state, ct);
            works = true;
            return response;
        }
        catch (LlmException ex) when (ex.Failure == LlmFailure.Unavailable)
        {
            works = false;
            throw;
        }
        finally
        {
            if (breaker.Leave(entry, works))
            {
                LogBreakerOpen(settings.Breaker.Failures, settings.Breaker.OpenSeconds);
            }
        }
    }

    private async Task<ChatResponse> RetryAsync(
        List<ChatMessage> messages, ChatOptions options, LlmCall call, CallState state, CancellationToken ct)
    {
        long? firstFailure = null;
        while (true)
        {
            state.Attempts++;
            try
            {
                return await InnerClient.GetResponseAsync(messages, options, ct);
            }
            catch (LlmException ex) when (ex.Retryable && state.Attempts <= settings.Retry.MaxRetries)
            {
                firstFailure ??= time.GetTimestamp();
                var pause = PauseAfter(state.Attempts);
                if (ex.RetryAfter is { } asked && asked > pause)
                {
                    pause = asked;
                }

                if (time.GetElapsedTime(firstFailure.Value) + pause > TimeSpan.FromSeconds(settings.Retry.WindowSeconds))
                {
                    throw;
                }

                LogRetry(call.Run.RunId, ex.ErrorType, state.Attempts, (int)pause.TotalMilliseconds);
                await Task.Delay(pause, time, ct);
            }
        }
    }

    /// <summary>1 s, 3 s, ... with up to a fifth more or less, so that the runs do not come back at the same moment.</summary>
    private static TimeSpan PauseAfter(int attempt)
    {
        var seconds = Math.Min(MaxPause.TotalSeconds, Math.Pow(3, attempt - 1));
#pragma warning disable CA5394 // it is no secret
        return TimeSpan.FromSeconds(seconds * (0.8 + (0.4 * Random.Shared.NextDouble())));
#pragma warning restore CA5394
    }

    /// <summary>Never throws: the answer is worth more than its record.</summary>
    private async Task RecordAsync(LlmCallRecord record, CancellationToken ct)
    {
        using var limit = new CancellationTokenSource(ct.IsCancellationRequested ? CancelledRecordTime : RecordTime, time);
        try
        {
            await store.AddAsync(record, limit.Token);
        }
        catch (Exception ex)
        {
            LogNotRecorded(record.Call.Run.RunId, ex.GetType().Name);
        }
    }

    private Activity? StartSpan(LlmCall call)
    {
        var span = AgentTelemetry.Source.StartActivity("gen_ai.chat", ActivityKind.Client);
        span?.SetTag("colorfly.run_id", call.Run.RunId.Value); // a summary is written outside the spans of its run
        span?.SetTag("colorfly.tenant_id", call.Run.Caller.TenantId);
        span?.SetTag("gen_ai.operation.name", "chat");
        span?.SetTag("gen_ai.system", "anthropic");
        span?.SetTag("gen_ai.request.model", call.Model ?? settings.ModelInUse);
        span?.SetTag("gen_ai.request.max_tokens", settings.MaxTokens);
        span?.SetTag("colorfly.llm.purpose", call.Purpose.ToString());
        span?.SetTag("colorfly.llm.effort", call.Effort);
        span?.SetTag("colorfly.llm.seq", call.Seq);
        return span;
    }

    private static void EndSpan(Activity? span, LlmCall call, CallState state)
    {
        if (span is null)
        {
            return;
        }

        span.SetTag("colorfly.llm.attempts", state.Attempts);
        if (call.StopReason is { } reason)
        {
            span.SetTag("gen_ai.response.finish_reasons", new[] { reason });
        }

        if (call.Usage is { } usage)
        {
            span.SetTag("gen_ai.usage.input_tokens", usage.TotalInput);
            span.SetTag("gen_ai.usage.cache_read.input_tokens", usage.CacheRead);
            span.SetTag("gen_ai.usage.cache_creation.input_tokens", usage.CacheWrite);
            span.SetTag("gen_ai.usage.output_tokens", usage.Output);
        }

        if (call.FirstEvent is { } first)
        {
            span.SetTag("colorfly.llm.first_event_ms", (int)first.TotalMilliseconds);
        }

        if (state.Error is not null)
        {
            span.SetTag("error.type", state.Error).SetStatus(ActivityStatusCode.Error);
        }
    }

    [LoggerMessage(EventId = 5003, EventName = "llm.retry", Level = LogLevel.Information, Message = "The model call of run {runId} failed with {error} in attempt {attempt}; the next one starts in {pause} ms")]
    private partial void LogRetry(Core.Runs.RunId runId, string error, int attempt, int pause);

    [LoggerMessage(EventId = 5004, EventName = "llm.failed", Level = LogLevel.Warning, Message = "The model call of run {runId} failed with {error} after {attempts} attempts")]
    private partial void LogFailed(Core.Runs.RunId runId, string error, int attempts);

    // An error, because somebody has to do something about it.
    [LoggerMessage(EventId = 5005, EventName = "llm.refused", Level = LogLevel.Error, Message = "The model service refused the call of run {runId} with {error}: check the API key, the account and the request")]
    private partial void LogRefused(Core.Runs.RunId runId, string error);

    [LoggerMessage(EventId = 5006, EventName = "llm.breaker_open", Level = LogLevel.Warning, Message = "{failures} model calls in a row failed: no calls for {seconds} s")]
    private partial void LogBreakerOpen(int failures, int seconds);

    [LoggerMessage(EventId = 5007, EventName = "llm.not_recorded", Level = LogLevel.Error, Message = "A model call of run {runId} was not recorded: {error}")]
    private partial void LogNotRecorded(Core.Runs.RunId runId, string error);

    private sealed class CallState
    {
        public int Attempts { get; set; }

        public string? Error { get; set; }
    }
}
