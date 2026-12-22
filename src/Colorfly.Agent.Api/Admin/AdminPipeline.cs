using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Colorfly.Agent.Api.Chat;
using Colorfly.Agent.Core.Admin;
using Colorfly.Agent.Core.Audit;
using Colorfly.Agent.Core.Tenancy;
using Colorfly.Agent.Infrastructure.Admin;
using Microsoft.Extensions.Options;

namespace Colorfly.Agent.Api.Admin;

/// <summary>
/// Around every request of <c>/admin/v1</c> on the admin listener (E14 §3.1, §5.1), in this order: the IP allow-list
/// (403, empty body), the block after failed authentications (429), the admin key (401 AUTH_FAILED), the optional
/// <c>Idempotency-Key</c> of mutating calls, and afterwards exactly one audit row <c>admin.&lt;area&gt;.&lt;action&gt;</c>
/// with actor, target, outcome, source IP and time (BR-ADM-E14-17). Every answer has <c>Cache-Control: no-store</c>.
/// </summary>
internal sealed partial class AdminPipeline(
    ClientAddress addresses,
    AdminLoginGuard guard,
    IAdminKeyStore keys,
    IIdempotencyStore idempotency,
    IAuditLog audit,
    IOptions<AdminOptions> options,
    TimeProvider time,
    ILogger<AdminPipeline> logger) : IMiddleware
{
    public const string Prefix = "/admin/v1";
    public const string IdempotencyHeader = "Idempotency-Key";
    public const string ReplayedHeader = "Idempotent-Replayed";

    private const string BearerPrefix = "Bearer ";
    private static readonly TimeSpan AuditTime = TimeSpan.FromSeconds(5);
    private static readonly ApiError AuthFailed = new(StatusCodes.Status401Unauthorized, "AUTH_FAILED", "Admin authentication failed.");
    private static readonly string[] RepeatedHeaders = ["ETag", "Location"];

    private readonly IPNetwork[] allowed = [.. options.Value.AllowedCidrs.Select(c => AdminOptions.ParseNetwork(c)!.Value)];

    public async Task InvokeAsync(HttpContext context, RequestDelegate next)
    {
        context.Response.Headers.CacheControl = "no-store";
        var address = addresses.Of(context);
        var record = new AdminAuditRecord();
        context.Features.Set(record);
        AdminKeyInfo? key = null;
        try
        {
            if (!Array.Exists(allowed, network => network.Contains(address)))
            {
                // No body and no route information (E14 §3.1 E2).
                (record.Area, record.Action) = ("auth", "ip_denied");
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }

            if (guard.BlockedFor(address) is { } wait)
            {
                (record.Area, record.Action) = ("auth", "blocked");
                await ApiError.RateLimited(wait).WriteAsync(context, countAsChatError: false);
                return;
            }

            key = await keys.VerifyAsync(Bearer(context), context.RequestAborted);
            if (key is null)
            {
                (record.Area, record.Action, record.Reason) = ("auth", "failed", ReasonOf(context));
                if (guard.ReportFailure(address, out var until))
                {
                    LogBlocked(options.Value.FailedAuthPerMinute, until);
                }

                await AuthFailed.WriteAsync(context, countAsChatError: false);
                return;
            }

            context.Features.Set(new AdminCaller(key.KeyId, key.Name));
            if (context.GetEndpoint()?.Metadata.GetMetadata<AdminActionMetadata>() is { } action)
            {
                (record.Area, record.Action) = (action.Area, action.Action);
            }

            if (HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method)
                || context.Request.Headers[IdempotencyHeader] is not [{ } idempotencyKey])
            {
                await RunAsync(context, next);
            }
            else
            {
                await RunOnceAsync(context, next, key, idempotencyKey, record);
            }
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            // Nobody is there to read an answer.
        }
        catch (Exception ex)
        {
            LogUnexpected(ex.GetType().FullName, ex.StackTrace);
            if (!context.Response.HasStarted)
            {
                var error = ex is TenantAdminException admin ? AdminResults.Of(admin) : ApiError.Internal(auditId: null);
                await error.WriteAsync(context, countAsChatError: false);
            }
        }
        finally
        {
            await WriteAuditAsync(context, record, key, address);
        }
    }

    /// <summary>The endpoint, with the answer of E03 for a path or a method that does not exist.</summary>
    private static async Task RunAsync(HttpContext context, RequestDelegate next)
    {
        await next(context);

        // 405 would tell which paths exist.
        if (context.Response is { HasStarted: false, ContentType: null, StatusCode: StatusCodes.Status404NotFound or StatusCodes.Status405MethodNotAllowed })
        {
            context.Response.Headers.Remove("Allow");
            await ApiError.NotFound.WriteAsync(context, countAsChatError: false);
        }
    }

    private static string Bearer(HttpContext context) =>
        context.Request.Headers.Authorization is [{ } value] && value.StartsWith(BearerPrefix, StringComparison.OrdinalIgnoreCase)
            ? value[BearerPrefix.Length..].Trim()
            : string.Empty;

    private static string ReasonOf(HttpContext context)
    {
        var presented = Bearer(context);
        return context.Request.Headers.ContainsKey(AuthenticationFilter.TenantHeader) || presented.StartsWith("sk_", StringComparison.Ordinal)
            ? "tenant_credentials"
            : presented.Length == 0 ? "missing"
            : AdminKey.TryParse(presented, out _, out _) ? "unknown_or_revoked"
            : "malformed";
    }

    private static byte[] HashRequest(HttpRequest request, byte[] body)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.UTF8.GetBytes($"{request.Method}\n{request.Path}{request.QueryString}\n"));
        hash.AppendData(body);
        return hash.GetHashAndReset();
    }

    /// <summary>Removes the values that are shown once: they are never stored (BR-TEN-E02-08, BR-TEN-E02-20).</summary>
    private static string? Redact(string? body, OneTimeFieldsMetadata? oneTime)
    {
        if (body is null || oneTime is null)
        {
            return body;
        }

        try
        {
            if (JsonNode.Parse(body) is not JsonObject json)
            {
                return body;
            }

            foreach (var field in oneTime.Fields.Where(json.ContainsKey))
            {
                json[field] = null;
            }

            return json.ToJsonString();
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// A mutating call with an <c>Idempotency-Key</c> (E14 §5.1): the first call runs and its answer is stored; a
    /// repetition within 24 h gets that answer and changes nothing. A key used for another request is refused.
    /// </summary>
    private async Task RunOnceAsync(HttpContext context, RequestDelegate next, AdminKeyInfo key, string idempotencyKey, AdminAuditRecord record)
    {
        var ct = context.RequestAborted;
        if (!IdempotencyKeyPattern().IsMatch(idempotencyKey))
        {
            await AdminResults.Invalid(IdempotencyHeader, "must have 1 to 100 printable ASCII characters without spaces").WriteAsync(context, countAsChatError: false);
            return;
        }

        context.Request.EnableBuffering();
        using var body = new MemoryStream();
        await context.Request.Body.CopyToAsync(body, ct);
        context.Request.Body.Position = 0;
        var hash = HashRequest(context.Request, body.ToArray());

        if (await idempotency.ClaimAsync(key.KeyId, idempotencyKey, hash, ct) is { } stored)
        {
            if (!CryptographicOperations.FixedTimeEquals(stored.RequestHash, hash))
            {
                record.Reason = "idempotency_key_reused";
                await AdminResults.Invalid(IdempotencyHeader, "was used for another request within 24 h").WriteAsync(context, countAsChatError: false);
                return;
            }

            if (stored.Status is not { } status)
            {
                record.Reason = "idempotency_key_running";
                await new ApiError(StatusCodes.Status409Conflict, "CONFLICT", "The first request with this Idempotency-Key is still running.")
                    .WriteAsync(context, countAsChatError: false);
                return;
            }

            record.Replayed = true;
            context.Response.StatusCode = status;
            context.Response.Headers[ReplayedHeader] = "true";
            foreach (var (name, value) in stored.Headers)
            {
                context.Response.Headers[name] = value;
            }

            if (stored.Body is not null)
            {
                context.Response.ContentType = stored.ContentType;
                await context.Response.WriteAsync(stored.Body, ct);
            }

            return;
        }

        var original = context.Response.Body;
        using var captured = new MemoryStream();
        context.Response.Body = captured;
        try
        {
            await RunAsync(context, next);
        }
        catch
        {
            await idempotency.ReleaseAsync(key.KeyId, idempotencyKey, CancellationToken.None);
            throw;
        }
        finally
        {
            context.Response.Body = original;
        }

        var answer = captured.Length == 0 ? null : Encoding.UTF8.GetString(captured.GetBuffer(), 0, (int)captured.Length);
        if (context.Response.StatusCode >= StatusCodes.Status500InternalServerError)
        {
            await idempotency.ReleaseAsync(key.KeyId, idempotencyKey, CancellationToken.None); // a repetition may succeed
        }
        else
        {
            var headers = RepeatedHeaders
                .Where(name => context.Response.Headers.ContainsKey(name))
                .ToDictionary(name => name, name => context.Response.Headers[name].ToString(), StringComparer.Ordinal);
            var oneTime = context.GetEndpoint()?.Metadata.GetMetadata<OneTimeFieldsMetadata>();
            await idempotency.CompleteAsync(
                key.KeyId,
                idempotencyKey,
                new StoredResponse(context.Response.StatusCode, context.Response.ContentType, Redact(answer, oneTime), headers, hash),
                CancellationToken.None);
        }

        captured.Position = 0;
        await captured.CopyToAsync(original, ct);
    }

    /// <summary>Exactly one row per call. A failure is logged and does not change the answer, which is given already.</summary>
    private async Task WriteAuditAsync(HttpContext context, AdminAuditRecord record, AdminKeyInfo? key, IPAddress address)
    {
        var status = context.Response.StatusCode;
        var payload = new Dictionary<string, object?>
        {
            ["actorType"] = "adminApi",
            ["keyId"] = key?.KeyId,
            ["ip"] = address.ToString(),
            ["method"] = context.Request.Method,
            ["path"] = context.Request.Path.Value,
            ["status"] = status,
        };
        if (record.Target.Count > 0)
        {
            payload["target"] = record.Target;
        }

        if (record.ChangedFields is not null)
        {
            payload["changedFields"] = record.ChangedFields;
        }

        if (record.Reason is not null)
        {
            payload["reason"] = record.Reason;
        }

        if (record.Replayed)
        {
            payload["replayed"] = true;
        }

        var outcome = record.Outcome ?? (status < StatusCodes.Status400BadRequest ? AuditOutcome.Succeeded : AuditOutcome.Failed);
        try
        {
            using var limit = new CancellationTokenSource(AuditTime, time);
            await audit.WriteEventAsync(new AuditEvent(record.Type, key?.Name ?? "anonymous", outcome) { Payload = payload }, limit.Token);
        }
        catch (Exception ex) when (ex is AuditWriteException or OperationCanceledException)
        {
            LogAuditFailed(record.Type, ex.GetType().Name);
        }
    }

    [GeneratedRegex(@"^[\x21-\x7E]{1,100}\z", RegexOptions.CultureInvariant)]
    private static partial Regex IdempotencyKeyPattern();

    [LoggerMessage(EventId = 14010, EventName = "admin.ip_blocked", Level = LogLevel.Warning, Message = "A client IP is blocked until {until} after {failures} failed admin authentications; the audit trail has the address")]
    private partial void LogBlocked(int failures, DateTimeOffset until);

    // Without the message of the exception, which can quote a request.
    [LoggerMessage(EventId = 14011, EventName = "admin.request_failed", Level = LogLevel.Error, Message = "An admin request failed with {type}\n{stack}")]
    private partial void LogUnexpected(string? type, string? stack);

    [LoggerMessage(EventId = 14012, EventName = "admin.audit_failed", Level = LogLevel.Error, Message = "The audit event {type} of an admin call was not stored: {error}")]
    private partial void LogAuditFailed(string type, string error);
}
