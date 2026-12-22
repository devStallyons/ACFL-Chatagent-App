using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using Colorfly.Agent.Api.Hosting;
using Colorfly.Agent.Core.Conversations;
using Colorfly.Agent.Core.Delivery;
using Colorfly.Agent.Core.Schedules;
using Microsoft.AspNetCore.Mvc;

namespace Colorfly.Agent.Api.Chat;

/// <summary>
/// The endpoints of E10: <c>POST /v1/confirmations/{confirmationId}</c> (FR-DLV-003, FR-API-016), and on the public
/// listener without a login the WhatsApp webhook, the one-click unsubscribe <c>/u/{token}</c> and the signed file link
/// <c>/f/{token}</c>.
/// </summary>
internal static class DeliveryEndpoints
{
    public const string DecideConfirmation = "decideConfirmation";
    private const int MaxBodyBytes = 16 * 1_024;
    private const int MaxWebhookBytes = 1_024 * 1_024;

    /// <summary>The one body of every refused signed link (BR-EXP-E09-37).</summary>
    internal const string InvalidLink = "This link has expired or is not valid.";

    public static void MapConfirmations(this IEndpointRouteBuilder endpoints) =>
        endpoints.MapPost("/confirmations/{confirmationId}", DecideAsync)
            .WithMetadata(new RequestSizeLimitAttribute(MaxBodyBytes))
            .WithName(DecideConfirmation)
            .WithTags("Confirmations")
            .WithSummary("Approve or reject a proposed action")
            .WithDescription("The answer to a colorfly.confirmation card. Sending the same decision again gives the same answer; 400 when the card expired or was decided the other way. 404 is the same for an unknown card and one of somebody else. 429 has a Retry-After header.")
            .Produces<DecisionBody>(StatusCodes.Status200OK)
            .ProducesErrors(400, 401, 403, 404, 429, 500);

    /// <summary>The routes without a login. They are not part of <c>contracts/openapi.json</c>.</summary>
    public static void MapDeliveryLinks(this IEndpointRouteBuilder endpoints)
    {
        var open = endpoints.MapListeners(AgentListeners.Public);
        open.MapGet("/webhooks/whatsapp", Verify).ExcludeFromDescription();
        open.MapPost("/webhooks/whatsapp", ReceiveAsync).WithMetadata(new RequestSizeLimitAttribute(MaxWebhookBytes)).ExcludeFromDescription();
        open.MapGet("/u/{token}", (HttpContext http, string token, IDeliveryLinks links) => Page(http, links, done: false)).ExcludeFromDescription();
        open.MapPost("/u/{token}", UnsubscribeAsync).WithMetadata(new RequestSizeLimitAttribute(MaxBodyBytes)).ExcludeFromDescription();
        open.MapGet("/f/{token}", DownloadAsync).ExcludeFromDescription();
    }

    private static async Task DecideAsync(
        HttpContext http, string confirmationId, RateLimits limits, IDeliverer deliverer, IServiceProvider services, SecurityEvents events, ChatTelemetry telemetry)
    {
        var caller = http.GetCaller();
        if (limits.TryCall(caller) is { } hit)
        {
            await RunEndpoints.RefuseAsync(http, caller, hit, events, telemetry);
            return;
        }

        var (approve, issues) = await ReadAsync(http);
        if (approve is null)
        {
            await ApiError.Invalid(issues).WriteAsync(http);
            return;
        }

        DecisionBody body;
        try
        {
            // Cards of schedules first (E11); every other card is a delivery of E10.
            if (services.GetService<IScheduler>() is { } scheduler
                && await scheduler.DecideAsync(caller, confirmationId, approve.Value, http.RequestAborted) is { } schedule)
            {
                body = new(schedule.ConfirmationId, schedule.Status, null, null, schedule.Reason, schedule.Message)
                {
                    ScheduleId = schedule.ScheduleId,
                    NextRunAt = schedule.NextRunAt,
                };
            }
            else
            {
                var decision = await deliverer.DecideAsync(caller, confirmationId, approve.Value, http.RequestAborted);
                body = new(
                    decision.ConfirmationId,
                    decision.Status,
                    decision.DeliveryId,
                    decision.DeliveryStatus is { } status ? DeliveryStatuses.ExternalOf(status) : null,
                    decision.Reason,
                    decision.Message);
            }
        }
        catch (NotFoundException)
        {
            await ApiError.NotFound.WriteAsync(http);
            return;
        }
        catch (ConfirmationException ex)
        {
            // The text is ours: expired, or already decided the other way.
            await new ApiError(StatusCodes.Status400BadRequest, "VALIDATION_FAILED", ex.Message) { Details = [new("decision", ex.Message)] }.WriteAsync(http);
            return;
        }

        http.Response.Headers.CacheControl = "no-store";
        await http.Response.WriteAsJsonAsync(body, http.RequestAborted);
    }

    private static async Task<(bool? Approve, IReadOnlyList<FieldIssue> Issues)> ReadAsync(HttpContext http)
    {
        if (http.Request.GetTypedHeaders().ContentType is not { } type || !type.MediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase))
        {
            return (null, [new("Content-Type", "must be application/json")]);
        }

        try
        {
            using var body = await JsonDocument.ParseAsync(http.Request.Body, cancellationToken: http.RequestAborted);
            var decision = body.RootElement.ValueKind == JsonValueKind.Object && body.RootElement.TryGetProperty("decision", out var value)
                && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            return decision switch
            {
                "approve" => (true, []),
                "reject" => (false, []),
                _ => (null, [new("decision", "must be approve or reject")]),
            };
        }
        catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            return (null, [new("body", string.Create(CultureInfo.InvariantCulture, $"max {MaxBodyBytes} bytes"))]);
        }
        catch (Exception ex) when (ex is JsonException or BadHttpRequestException or InvalidOperationException)
        {
            return (null, [new("body", "must be valid JSON")]);
        }
    }

    // GET /webhooks/whatsapp: the subscription check of Meta.
    private static IResult Verify(HttpContext http, IWhatsAppWebhook webhook)
    {
        var query = http.Request.Query;
        if (webhook.Verify(query["hub.mode"], query["hub.verify_token"], query["hub.challenge"]) is { } challenge)
        {
            return Results.Text(challenge, "text/plain");
        }

        webhook.Rejected("verify_token");
        return Results.StatusCode(StatusCodes.Status403Forbidden);
    }

    // POST /webhooks/whatsapp: statuses, messages and template updates. 500 makes Meta send it again.
    private static async Task<IResult> ReceiveAsync(HttpContext http, IWhatsAppWebhook webhook)
    {
        byte[] body;
        try
        {
            using var buffer = new MemoryStream();
            await http.Request.Body.CopyToAsync(buffer, http.RequestAborted);
            body = buffer.ToArray();
        }
        catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            webhook.Rejected("too_large");
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        }

        if (!webhook.IsSigned(body, http.Request.Headers["X-Hub-Signature-256"]))
        {
            webhook.Rejected("signature");
            return Results.StatusCode(StatusCodes.Status401Unauthorized);
        }

        try
        {
            await webhook.ProcessAsync(body, http.RequestAborted);
        }
        catch (WebhookTooEarlyException)
        {
            return Results.StatusCode(StatusCodes.Status500InternalServerError); // Meta sends it again; not a refusal
        }
        catch (Exception ex) when (!http.RequestAborted.IsCancellationRequested && ex is not OutOfMemoryException)
        {
            webhook.Rejected("processing");
            return Results.StatusCode(StatusCodes.Status500InternalServerError);
        }

        return Results.Ok();
    }

    // GET /u/{token}: a page with one button; changes nothing (link scanners open it).
    private static IResult Page(HttpContext http, IDeliveryLinks links, bool done)
    {
        http.Response.Headers.CacheControl = "no-store";
        http.Response.Headers["Referrer-Policy"] = "no-referrer";
        return Results.Content(links.UnsubscribePage(http.Request.Path, done), "text/html; charset=utf-8");
    }

    // POST /u/{token}: RFC 8058 one-click, or the button of the page. Always 200 (DR-0129).
    private static async Task<IResult> UnsubscribeAsync(HttpContext http, string token, IDeliveryLinks links)
    {
        var oneClick = false;
        if (http.Request.HasFormContentType)
        {
            try
            {
                var form = await http.Request.ReadFormAsync(http.RequestAborted);
                oneClick = form["List-Unsubscribe"] == "One-Click";
            }
            catch (Exception ex) when (ex is InvalidDataException or BadHttpRequestException or IOException)
            {
                oneClick = false;
            }
        }

        if (oneClick)
        {
            await links.UnsubscribeAsync(token, http.RequestAborted);
        }

        return Page(http, links, done: true);
    }

    // GET /f/{token}: one 404 with one text for a bad, expired or revoked link, and no hint which check failed (UC-EXP-04).
    private static async Task DownloadAsync(HttpContext http, string token, IDeliveryLinks links, RateLimits limits, ClientAddress addresses)
    {
        var headers = http.Response.Headers;
        headers.CacheControl = "private, no-store";
        headers["Referrer-Policy"] = "no-referrer";
        headers.XContentTypeOptions = "nosniff";
        var client = addresses.Of(http);
        if (limits.TryOpenLink(client) is { } hit)
        {
            http.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            headers.RetryAfter = Math.Max(1, (int)Math.Ceiling(hit.RetryAfter.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
            return;
        }

        if (await links.OpenFileAsync(token, NetworkOf(client), http.RequestAborted) is not { } file)
        {
            http.Response.StatusCode = StatusCodes.Status404NotFound;
            http.Response.ContentType = "text/plain; charset=utf-8";
            await http.Response.WriteAsync(InvalidLink, http.RequestAborted);
            return;
        }

        await using var content = file.Content;
        headers.ContentType = file.Mime;
        headers.ContentDisposition = $"attachment; filename=\"{file.Name}\"";
        headers.ContentLength = file.Size;
        await content.CopyToAsync(http.Response.Body, http.RequestAborted);
    }

    /// <summary>The network of a client for the audit: <c>/24</c> for IPv4 (UC-EXP-04 step 4), <c>/48</c> for IPv6.</summary>
    internal static string NetworkOf(IPAddress client)
    {
        var bytes = client.GetAddressBytes();
        var kept = client.AddressFamily == AddressFamily.InterNetwork ? 3 : 6;
        Array.Clear(bytes, kept, bytes.Length - kept);
        return string.Create(CultureInfo.InvariantCulture, $"{new IPAddress(bytes)}/{kept * 8}");
    }

    /// <summary>The answer.</summary>
    /// <param name="ConfirmationId">The card.</param>
    /// <param name="Status"><c>approved</c> or <c>rejected</c>; for a card of a schedule the status of the schedule: <c>Active</c>, <c>Draft</c> or <c>Stopped</c>.</param>
    /// <param name="DeliveryId">The delivery an approval made.</param>
    /// <param name="DeliveryStatus"><c>queued</c>, <c>sent</c>, <c>delivered</c>, <c>read</c> or <c>failed</c>.</param>
    /// <param name="Reason">Why an approved delivery was cancelled at once, such as <c>OPTED_OUT</c>, or why a schedule stays a Draft.</param>
    /// <param name="Message">A text the client can show.</param>
    internal sealed record DecisionBody(
        string ConfirmationId,
        string Status,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? DeliveryId,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? DeliveryStatus,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Reason,
        string Message)
    {
        /// <summary>The schedule of a card of kind <c>schedule</c> or <c>stopSchedule</c>.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public Guid? ScheduleId { get; init; }

        /// <summary>The first run of a schedule that is now Active.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public DateTimeOffset? NextRunAt { get; init; }
    }

    /// <summary>The request for the description. The endpoint reads the JSON itself, so that every mistake names its field.</summary>
    internal sealed record DecisionInput
    {
        [Description("approve sends the delivery; reject drops it.")]
        [RegularExpression("^(approve|reject)$")]
        public required string Decision { get; init; }
    }
}
