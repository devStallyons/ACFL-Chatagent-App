using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Colorfly.Agent.Api.Chat;
using Colorfly.Agent.Core.Admin;
using Colorfly.Agent.Core.Audit;
using Colorfly.Agent.Core.Runs;
using Colorfly.Agent.Core.Tenancy;
using Microsoft.AspNetCore.Http.Features;

namespace Colorfly.Agent.Api.Admin;

/// <summary>The admin key behind a request of <c>/admin/v1</c>; set by <see cref="AdminPipeline"/> after authentication.</summary>
/// <param name="KeyId">The 8 characters after <c>ak_</c>.</param>
/// <param name="Name">Name of the key: the actor of the audit trail (BR-ADM-E14-17).</param>
internal sealed record AdminCaller(string KeyId, string Name)
{
    /// <summary>The actor for the core services that the CLI uses as well.</summary>
    public Actor Actor => new(Name, ActorType.AdminApi);
}

/// <summary>Endpoint metadata: the audit event <c>admin.&lt;area&gt;.&lt;action&gt;</c> of every call of the endpoint.</summary>
/// <param name="Area">For example <c>tenant</c>.</param>
/// <param name="Action">For example <c>create</c>.</param>
internal sealed record AdminActionMetadata(string Area, string Action);

/// <summary>
/// Endpoint metadata: fields of the JSON answer that are shown once, such as a new secret. A repetition with the same
/// <c>Idempotency-Key</c> gets them as null, because they are never stored (BR-TEN-E02-08).
/// </summary>
internal sealed record OneTimeFieldsMetadata(params string[] Fields);

/// <summary>
/// What the audit row of the call will hold (BR-ADM-E14-17). The pipeline creates it; endpoints add the target and the
/// changed field names, never values of secrets or addresses.
/// </summary>
internal sealed class AdminAuditRecord
{
    public string Area { get; set; } = "route";

    public string Action { get; set; } = "unknown";

    public Dictionary<string, object?> Target { get; } = new(StringComparer.Ordinal);

    public IReadOnlyList<string>? ChangedFields { get; set; }

    /// <summary>Overrides the outcome that follows from the status code, for example NoOp.</summary>
    public AuditOutcome? Outcome { get; set; }

    /// <summary>Why the call was refused; never told to the caller.</summary>
    public string? Reason { get; set; }

    public bool Replayed { get; set; }

    public string Type => $"admin.{Area}.{Action}";
}

internal static class AdminHttpExtensions
{
    public static AdminCaller GetAdminCaller(this HttpContext http) => http.Features.GetRequiredFeature<AdminCaller>();

    public static AdminAuditRecord GetAdminAudit(this HttpContext http) => http.Features.GetRequiredFeature<AdminAuditRecord>();

    /// <summary>Names the audit event of the endpoint and its documented answers.</summary>
    public static RouteHandlerBuilder AdminAction(this RouteHandlerBuilder endpoint, string area, string action, string summary)
    {
        endpoint.WithMetadata(new AdminActionMetadata(area, action))
            .WithName($"{area}.{action}")
            .WithTags(area)
            .WithSummary(summary)
            .Produces(StatusCodes.Status403Forbidden); // IP outside Admin:AllowedCidrs: empty body
        foreach (var status in new[] { 401, 429, 500 })
        {
            endpoint.Produces<ErrorBody>(status);
        }

        return endpoint;
    }

    public static RouteHandlerBuilder AdminErrors(this RouteHandlerBuilder endpoint, params ReadOnlySpan<int> statuses)
    {
        foreach (var status in statuses)
        {
            endpoint.Produces<ErrorBody>(status);
        }

        return endpoint;
    }
}

/// <summary>Answers of the admin endpoints: JSON in camelCase with enums as text, and the one error body of E03.</summary>
internal static class AdminResults
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    public static IResult Ok<T>(T value, int status = StatusCodes.Status200OK) => Results.Json(value, Json, statusCode: status);

    public static IResult Error(ApiError error) => new ErrorResult(error);

    public static ApiError Invalid(string field, string issue) => ApiError.Invalid(new FieldIssue(field, issue));

    /// <summary>The errors of the core services, with the HTTP status of E02 §5.3.</summary>
    public static ApiError Of(TenantAdminException error)
    {
        ArgumentNullException.ThrowIfNull(error);
        if (error.Error == TenantAdminError.ValidationFailed && error.Fields.Count > 0)
        {
            return ApiError.Invalid([.. error.Fields.Select(f => new FieldIssue(f.Field, f.Message))]);
        }

        var status = error.Error switch
        {
            TenantAdminError.ValidationFailed => StatusCodes.Status400BadRequest,
            TenantAdminError.NotFound => StatusCodes.Status404NotFound,
            TenantAdminError.Conflict => StatusCodes.Status409Conflict,
            TenantAdminError.PreconditionFailed => StatusCodes.Status412PreconditionFailed,
            TenantAdminError.TestFailed => StatusCodes.Status422UnprocessableEntity,
            _ => StatusCodes.Status503ServiceUnavailable,
        };
        var details = error.Test?.Checks
            .Where(c => c.Status == ConnectionCheckStatus.Fail)
            .Select(c => new FieldIssue(c.Name, string.IsNullOrEmpty(c.Detail) ? "failed" : c.Detail))
            .ToList() ?? [];
        return new ApiError(status, error.Code, error.Message) { Details = details };
    }

    /// <summary>Reads the JSON body. Null with an error when it is missing or not of the type.</summary>
    public static async Task<(T? Value, ApiError? Error)> ReadAsync<T>(HttpRequest request, bool optional = false)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.ContentLength is 0 or null && request.Headers.TransferEncoding.Count == 0)
        {
            return optional ? (null, null) : (null, Invalid("body", "a JSON object is required"));
        }

        try
        {
            var value = await JsonSerializer.DeserializeAsync<T>(request.Body, Json, request.HttpContext.RequestAborted);
            return value is null ? (null, Invalid("body", "must be a JSON object")) : (value, null);
        }
        catch (JsonException ex)
        {
            // The path names the field; the message of the exception could quote the value.
            return (null, Invalid(string.IsNullOrEmpty(ex.Path) || ex.Path == "$" ? "body" : ex.Path.TrimStart('$', '.'), "is not valid JSON of the expected type"));
        }
    }

    /// <summary>Reads <c>page</c> (from 1) and <c>pageSize</c> (1-200, default 50) of E14 §5.1.</summary>
    public static ApiError? Paging(string? pageText, string? pageSizeText, out int page, out int pageSize)
    {
        page = 1;
        pageSize = AdminPaging.DefaultPageSize;
        var issues = new List<FieldIssue>();
        if (!string.IsNullOrEmpty(pageText) && !(int.TryParse(pageText, NumberStyles.None, CultureInfo.InvariantCulture, out page) && page >= 1))
        {
            issues.Add(new("page", "must be a whole number from 1"));
        }

        if (!string.IsNullOrEmpty(pageSizeText)
            && !(int.TryParse(pageSizeText, NumberStyles.None, CultureInfo.InvariantCulture, out pageSize) && pageSize is >= 1 and <= AdminPaging.MaxPageSize))
        {
            issues.Add(new("pageSize", string.Create(CultureInfo.InvariantCulture, $"must be a whole number from 1 to {AdminPaging.MaxPageSize}")));
        }

        return issues.Count == 0 ? null : ApiError.Invalid(issues);
    }

    private sealed class ErrorResult(ApiError error) : IResult
    {
        public Task ExecuteAsync(HttpContext httpContext) => error.WriteAsync(httpContext, countAsChatError: false);
    }
}

/// <summary>
/// Turns the errors of the core services into answers, inside the endpoint, so that a stored idempotent answer holds
/// them too. Every admin endpoint has it.
/// </summary>
internal sealed partial class AdminErrorFilter(ILogger<AdminErrorFilter> logger) : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        try
        {
            return await next(context);
        }
        catch (TenantAdminException ex)
        {
            return AdminResults.Error(AdminResults.Of(ex));
        }
        catch (TenantDbUnavailableException ex)
        {
            // E14 §3.12 E3: the codes could not be checked, and nothing was stored.
            return AdminResults.Error(new ApiError(StatusCodes.Status503ServiceUnavailable, TenantDbUnavailableException.ErrorCode, $"The tenant database is not available ({ex.Reason}); nothing was stored."));
        }
        catch (RunStoreException ex)
        {
            LogStoreFailed(ex.Message);
            return AdminResults.Error(ApiError.Internal(auditId: null)); // E14 §5.1 has no code of its own for the agent database
        }
    }

    [LoggerMessage(EventId = 14001, EventName = "admin.store_failed", Level = LogLevel.Error, Message = "An admin call failed: {reason}")]
    private partial void LogStoreFailed(string reason);
}
