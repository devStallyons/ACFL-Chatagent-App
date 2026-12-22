using System.Globalization;
using Colorfly.Agent.Core.Runs;

namespace Colorfly.Agent.Api.Chat;

/// <summary>An error before a stream opens, with its HTTP status and the text of the catalogue (E03 §5.8).</summary>
internal sealed record ApiError(int Status, string Code, string Message)
{
    public static readonly ApiError AuthFailed = new(StatusCodes.Status401Unauthorized, "AUTH_FAILED", "This app is not authorised. Contact support.");

    public static readonly ApiError TenantDisabled = new(StatusCodes.Status403Forbidden, "TENANT_DISABLED", "Reporting is paused for your company.");

    /// <summary>An administrator blocked the user (E14 §3.9, DR-0100).</summary>
    public static readonly ApiError UserBlocked = new(StatusCodes.Status403Forbidden, "USER_BLOCKED", "Your access to reports is paused. Contact your admin.");

    public static readonly ApiError NotFound = new(StatusCodes.Status404NotFound, "NOT_FOUND", "Not found.");

    public static readonly ApiError ThreadBusy = new(StatusCodes.Status409Conflict, "THREAD_BUSY", "Still working on your last question.");

    /// <summary>Clients try once more after 5 s ([DR-0097]).</summary>
    public static readonly ApiError ServiceStopping = new(
        StatusCodes.Status503ServiceUnavailable, "SERVICE_STOPPING", RunErrorText.Of(RunErrorCode.ServiceStopping, auditId: null)) { RetryAfterSeconds = 5 };

    public string? AuditId { get; init; }

    public IReadOnlyList<FieldIssue> Details { get; init; } = [];

    public int? RetryAfterSeconds { get; init; }

    public static ApiError Invalid(params IReadOnlyList<FieldIssue> issues) => new(
        StatusCodes.Status400BadRequest,
        "VALIDATION_FAILED",
        $"The request is not valid: {string.Join("; ", issues.Select(i => $"{i.Field}: {i.Issue}"))}.") { Details = issues };

    public static ApiError RateLimited(TimeSpan wait)
    {
        var seconds = Math.Max(1, (int)Math.Ceiling(wait.TotalSeconds));
        return new(
            StatusCodes.Status429TooManyRequests,
            "RATE_LIMITED",
            string.Create(CultureInfo.InvariantCulture, $"Too many requests, try again in {seconds} s.")) { RetryAfterSeconds = seconds };
    }

    public static ApiError Internal(string? auditId) =>
        new(StatusCodes.Status500InternalServerError, "INTERNAL", RunErrorText.Of(RunErrorCode.Internal, auditId)) { AuditId = auditId };

    /// <summary>Answers the request with this error. Call it only before the response has started.</summary>
    public Task WriteAsync(HttpContext http) => WriteAsync(http, countAsChatError: true);

    /// <param name="http">The request.</param>
    /// <param name="countAsChatError">False for the admin API, whose errors are no errors of the <c>/v1</c> API.</param>
    public Task WriteAsync(HttpContext http, bool countAsChatError)
    {
        http.Response.StatusCode = Status;
        http.Response.Headers.CacheControl = "no-store";
        if (RetryAfterSeconds is { } seconds)
        {
            http.Response.Headers.RetryAfter = seconds.ToString(CultureInfo.InvariantCulture);
        }

        if (countAsChatError)
        {
            http.RequestServices.GetRequiredService<ChatTelemetry>().CountError(Code, http.Features.Get<TenantUserContext>()?.TenantId);
        }

        return http.Response.WriteAsJsonAsync(new ErrorBody(new(Code, Message, AuditId, Details)), CancellationToken.None);
    }
}

/// <summary>The one error body of all REST endpoints. All four fields are always there.</summary>
internal sealed record ErrorBody(ErrorContent Error);

/// <param name="Code">Code of the catalogue.</param>
/// <param name="Message">Text a client can show.</param>
/// <param name="AuditId">Reference for support; null when nothing was written to the audit trail for this answer.</param>
/// <param name="Details">The wrong fields, for <c>VALIDATION_FAILED</c>; else empty.</param>
internal sealed record ErrorContent(string Code, string Message, string? AuditId, IReadOnlyList<FieldIssue> Details);

/// <param name="Field">Header, or path in the body.</param>
/// <param name="Issue">What is wrong, never the value itself.</param>
internal sealed record FieldIssue(string Field, string Issue);

/// <summary>Texts of the <c>RUN_ERROR</c> codes (E03 §5.8). Never anything else: no reason, no exception text (BR-API-E03-20).</summary>
internal static class RunErrorText
{
    public static string Of(RunErrorCode code, string? auditId) => code switch
    {
        RunErrorCode.BudgetExceeded => "Monthly AI limit reached. Contact your admin.",
        RunErrorCode.ScopeUnresolved => "Your user code is not linked to any area in the reports. Contact your admin.",
        RunErrorCode.TenantDbUnavailable => "Your company database is not reachable right now.",
        RunErrorCode.QueryTimeout => "That query took too long; try a shorter period.",
        RunErrorCode.QueryRejected => "I could not answer that reliably.",
        RunErrorCode.LlmUnavailable => "The AI service is unavailable; try again shortly.",
        RunErrorCode.Cancelled => "Stopped.",
        RunErrorCode.ServiceStopping => "The service is restarting. Please ask again in a moment.",
        _ => auditId is null ? "Something went wrong." : $"Something went wrong (ref {auditId}).",
    };
}
