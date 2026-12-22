using System.Text.Json;
using System.Text.RegularExpressions;
using Anthropic.Exceptions;
using Colorfly.Agent.Core.Llm;

namespace Colorfly.Agent.Infrastructure.Llm;

/// <summary>What an error of the SDK means for a run (E05 §9). Takes over the type of the error, never its text.</summary>
internal static partial class ClaudeErrors
{
    /// <summary>False for an exception that does not come from the call.</summary>
    public static bool IsFailure(Exception exception) =>
        exception is AnthropicException or OperationCanceledException or TimeoutException or JsonException or HttpRequestException or IOException;

    public static LlmException Translate(Exception exception, TimeSpan? retryAfter) => exception switch
    {
        AnthropicApiException api => FromStatus((int)api.StatusCode, TypeOf(api) ?? $"http_{(int)api.StatusCode}", retryAfter),
        OperationCanceledException or TimeoutException => Unavailable("timeout"),
        AnthropicInvalidDataException or JsonException => Unavailable("stream_broken"),
        AnthropicIOException or HttpRequestException or IOException => Unavailable("network"),
        AnthropicServiceException stream => FromType(TypeOf(stream) ?? "stream_error"), // sent after the first event
        _ => Unavailable("sdk_error"),
    };

    private static LlmException FromStatus(int status, string type, TimeSpan? retryAfter) => status switch
    {
        400 or 404 or 413 or 422 => new(LlmFailure.Rejected, type, retryable: false),
        408 or 429 or >= 500 => new(LlmFailure.Unavailable, type, retryable: true) { RetryAfter = retryAfter },
        _ => new(LlmFailure.Unavailable, type, retryable: false), // key, payment or permission: trying again does not help
    };

    private static LlmException FromType(string type) => type switch
    {
        "invalid_request_error" or "not_found_error" or "request_too_large" => new(LlmFailure.Rejected, type, retryable: false),
        "authentication_error" or "billing_error" or "permission_error" => new(LlmFailure.Unavailable, type, retryable: false),
        _ => Unavailable(type),
    };

    private static LlmException Unavailable(string type) => new(LlmFailure.Unavailable, type, retryable: true);

    private static string? TypeOf(AnthropicServiceException exception)
    {
        try
        {
            return exception.Type?.Raw() is { } type && TypeName().IsMatch(type) ? type : null;
        }
        catch (Exception ex) when (ex is AnthropicException or JsonException)
        {
            return null; // the body is not what it should be
        }
    }

    [GeneratedRegex(@"\A[a-z_]{1,40}\z", RegexOptions.CultureInvariant)]
    private static partial Regex TypeName();
}

/// <summary>Notes the header <c>retry-after</c>, which the exceptions of the SDK do not have.</summary>
internal sealed class RetryAfterHandler(TimeProvider time) : DelegatingHandler
{
    private readonly AsyncLocal<RetryAfter?> current = new();

    /// <summary>Gets the header of the next request of the caller.</summary>
    public RetryAfter Listen()
    {
        var result = new RetryAfter();
        current.Value = result;
        return result;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var response = await base.SendAsync(request, cancellationToken);
        if (current.Value is { } listener && response.Headers.RetryAfter is { } header)
        {
            listener.Value = header.Delta ?? header.Date - time.GetUtcNow();
        }

        return response;
    }
}

internal sealed class RetryAfter
{
    public TimeSpan? Value { get; set; }
}
