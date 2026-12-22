using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Colorfly.Agent.Core.Audit;
using Colorfly.Agent.Core.Conversations;
using Colorfly.Agent.Core.Runs;
using Microsoft.AspNetCore.Mvc;

namespace Colorfly.Agent.Api.Chat;

/// <summary><c>POST /v1/feedback</c>: thumbs up or down for an answer (FR-ANS-008).</summary>
internal static class FeedbackEndpoints
{
    public const string SendFeedback = "sendFeedback";
    private const int MaxBodyBytes = 16 * 1_024;
    private static readonly TimeSpan AuditTime = TimeSpan.FromSeconds(5);

    public static void MapFeedback(this IEndpointRouteBuilder endpoints) =>
        endpoints.MapPost("/feedback", SaveAsync)
            .WithMetadata(new RequestSizeLimitAttribute(MaxBodyBytes))
            .WithName(SendFeedback)
            .WithTags("Feedback")
            .WithSummary("Rate an answer with a thumb up or down")
            .WithDescription("One rating per run: sending it again replaces the first one. 400 while the run is still running and after it was cancelled. 429 has a Retry-After header.")
            .Produces<FeedbackBody>(StatusCodes.Status200OK)
            .ProducesErrors(400, 401, 403, 404, 429, 500);

    private static async Task SaveAsync(
        HttpContext http, RateLimits limits, IFeedbackStore store, IAuditLog audit, SecurityEvents events, ChatTelemetry telemetry)
    {
        var caller = http.GetCaller();
        if (limits.TryCall(caller) is { } hit)
        {
            await RunEndpoints.RefuseAsync(http, caller, hit, events, telemetry);
            return;
        }

        var (feedback, issues) = await ReadAsync(http);
        if (feedback is null)
        {
            await ApiError.Invalid(issues).WriteAsync(http);
            return;
        }

        Guid? id;
        try
        {
            id = await store.SaveAsync(caller, feedback, http.RequestAborted);
        }
        catch (NotFoundException)
        {
            await ApiError.NotFound.WriteAsync(http);
            return;
        }

        if (id is not { } saved)
        {
            await ApiError.Invalid([new FieldIssue("runId", "the run has no answer to rate")]).WriteAsync(http);
            return;
        }

        var rating = feedback.Rating == FeedbackRating.Up ? "up" : "down";
        using (var limit = new CancellationTokenSource(AuditTime))
        {
            // When this fails the caller gets an error and can send the same rating again.
            await audit.WriteEventAsync(
                new AuditEvent("feedback.recorded", caller.UserId, AuditOutcome.Succeeded)
                {
                    TenantId = caller.TenantId,
                    RunId = feedback.RunId.Value,
                    Payload = new Dictionary<string, object?>
                    {
                        ["feedbackId"] = saved,
                        ["rating"] = rating,
                        ["commentLength"] = feedback.Comment?.Length ?? 0, // never the text
                    },
                },
                limit.Token);
        }

        telemetry.CountFeedback(rating, caller.TenantId);
        http.Response.Headers.CacheControl = "no-store";
        await http.Response.WriteAsJsonAsync(new FeedbackBody(saved), http.RequestAborted);
    }

    private static async Task<(Feedback? Feedback, IReadOnlyList<FieldIssue> Issues)> ReadAsync(HttpContext http)
    {
        if (http.Request.GetTypedHeaders().ContentType is not { } type || !type.MediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase))
        {
            return (null, [new("Content-Type", "must be application/json")]);
        }

        try
        {
            using var body = await JsonDocument.ParseAsync(http.Request.Body, cancellationToken: http.RequestAborted);
            return Read(body.RootElement);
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

    private static (Feedback? Feedback, IReadOnlyList<FieldIssue> Issues) Read(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object)
        {
            return (null, [new("body", "must be a JSON object")]);
        }

        var issues = new List<FieldIssue>();
        var runId = TextOf(body, "runId");
        if (runId is null || !ClientId.IsValid(runId))
        {
            issues.Add(new("runId", "must be 8 to 64 characters of A-Z a-z 0-9 _ -"));
        }

        FeedbackRating? rating = TextOf(body, "rating") switch { "up" => FeedbackRating.Up, "down" => FeedbackRating.Down, _ => null };
        if (rating is null)
        {
            issues.Add(new("rating", "must be up or down"));
        }

        string? comment = null;
        if (body.TryGetProperty("comment", out var value) && value.ValueKind != JsonValueKind.Null)
        {
            if (value.ValueKind == JsonValueKind.String)
            {
                comment = Clean(value.GetString()!);
            }
            else
            {
                issues.Add(new("comment", "must be a text"));
            }
        }

        if (comment?.Length > Feedback.MaxCommentLength)
        {
            issues.Add(new("comment", string.Create(CultureInfo.InvariantCulture, $"max {Feedback.MaxCommentLength} characters")));
        }

        return issues.Count > 0 ? (null, issues) : (new(new(runId!), rating!.Value, comment is { Length: > 0 } ? comment : null), []);
    }

    private static string? TextOf(JsonElement body, string name) =>
        body.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    /// <summary>NFC and no control characters but line breaks (BR-ANS-E08-42).</summary>
    private static string Clean(string comment) =>
        string.Concat(comment.Normalize(NormalizationForm.FormC).Where(c => c == '\n' || !char.IsControl(c))).Trim();

    /// <summary>The answer.</summary>
    internal sealed record FeedbackBody(Guid FeedbackId);

    /// <summary>The request for the description. The endpoint reads the JSON itself, so that every mistake names its field.</summary>
    internal sealed record FeedbackInput
    {
        [Description("The run whose answer is rated. It must be one of the same user.")]
        [RegularExpression("^[A-Za-z0-9_-]{8,64}$")]
        public required string RunId { get; init; }

        [RegularExpression("^(up|down)$")]
        public required string Rating { get; init; }

        [Description("What was good or wrong, in the words of the user.")]
        [MaxLength(Feedback.MaxCommentLength)]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Comment { get; init; }
    }
}
