using System.Globalization;
using System.Text.Json.Nodes;
using Colorfly.Agent.Api.Chat;
using Colorfly.Agent.Core.Admin;
using Colorfly.Agent.Core.Catalogues;
using Colorfly.Agent.Core.Tenancy;

namespace Colorfly.Agent.Api.Admin;

/// <summary>
/// The thumbs-down review queue and its promotions (E14 §3.7, §5.2, FR-ADM-007), and the approved example store (E06 §3.7,
/// §5.6, FR-CAT-011). <c>colorfly-admin promotions</c> calls the same <see cref="IFeedbackReview"/>.
/// </summary>
internal static class AdminFeedbackEndpoints
{
    public static void MapAdminFeedback(this RouteGroupBuilder admin)
    {
        admin.MapGet("/feedback", ListAsync)
            .AdminAction("feedback", "list", "List feedback, newest first, paged; filters status (Open, Reviewed, Promoted, Dismissed, Closed), rating, tenantId, from and to")
            .Produces<AdminPage<FeedbackItem>>()
            .AdminErrors(400, 404, 503);
        admin.MapGet("/feedback/{feedbackId:guid}", GetAsync)
            .AdminAction("feedback", "get", "Show a feedback with the summary of its run from the audit trail: no result rows, personal data masked")
            .Produces<FeedbackDetail>()
            .AdminErrors(404, 503);
        admin.MapPost("/feedback/{feedbackId:guid}/review", ReviewAsync)
            .AdminAction("feedback", "review", "Record the cause of a feedback: status Reviewed, or Dismissed for no_issue")
            .Accepts<ReviewInput>("application/json")
            .Produces<FeedbackItem>()
            .AdminErrors(400, 404, 409, 503);
        admin.MapPost("/feedback/{feedbackId:guid}/promote", PromoteAsync)
            .AdminAction("feedback", "promote", "Promote a reviewed feedback to the example store or the golden set; the SQL must pass the guard")
            .Accepts<PromoteInput>("application/json")
            .Produces<Promotion>(StatusCodes.Status201Created)
            .AdminErrors(400, 404, 409, 503);
        admin.MapGet("/promotions", ListPromotionsAsync)
            .AdminAction("promotion", "list", "List promotions, oldest first, paged; filters status (Pending, Exported, Applied) and target")
            .Produces<AdminPage<Promotion>>()
            .AdminErrors(400, 503);
        admin.MapGet("/promotions/{promotionId:guid}", GetPromotionAsync)
            .AdminAction("promotion", "get", "Show a promotion")
            .Produces<Promotion>()
            .AdminErrors(404, 503);

        admin.MapGet("/examples", ListExamplesAsync)
            .AdminAction("example", "list", "List the approved examples of Tier 3, newest store version first, paged; filter status (active, retired)")
            .Produces<AdminPage<ApprovedExample>>()
            .AdminErrors(400, 503);
        admin.MapPost("/examples", AddExampleAsync)
            .AdminAction("example", "add", "Store an approved example; its SQL must pass the guard, and the describe check on validateTenantId when given")
            .Accepts<ExampleBody>("application/json")
            .Produces<ApprovedExample>(StatusCodes.Status201Created)
            .AdminErrors(400, 404, 409, 503);
        admin.MapPatch("/examples/{exampleId:guid}", SetExampleStatusAsync)
            .AdminAction("example", "set_status", "Retire an example, or make it active again")
            .Accepts<ExampleStatusInput>("application/json")
            .Produces<ApprovedExample>()
            .AdminErrors(400, 404, 503);
    }

    private static async Task<IResult> ListAsync(
        HttpContext http, IFeedbackReview review, ITenantRegistry tenants, string? status, string? rating, string? tenantId, string? from, string? to, string? page, string? pageSize)
    {
        if (AdminResults.Paging(page, pageSize, out var number, out var size) is { } error)
        {
            return AdminResults.Error(error);
        }

        var issues = new List<FieldIssue>();
        var start = TimeOf(from, "from", issues);
        var end = TimeOf(to, "to", issues);
        if (issues.Count > 0)
        {
            return AdminResults.Error(ApiError.Invalid(issues));
        }

        Guid? tenant = null;
        if (!string.IsNullOrEmpty(tenantId))
        {
            http.GetAdminAudit().Target["tenantId"] = tenantId;
            tenant = tenants.TryResolve(tenantId, out var entry)
                ? entry.TenantId
                : throw new TenantAdminException(TenantAdminError.NotFound, "There is no tenant with this identifier.");
        }

        return AdminResults.Ok(await review.ListAsync(new(status, rating, tenant, start, end), number, size, http.RequestAborted));
    }

    private static async Task<IResult> GetAsync(HttpContext http, IFeedbackReview review, Guid feedbackId)
    {
        http.GetAdminAudit().Target["feedbackId"] = feedbackId;
        return AdminResults.Ok(await review.GetAsync(feedbackId, http.RequestAborted));
    }

    private static async Task<IResult> ReviewAsync(HttpContext http, IFeedbackReview review, Guid feedbackId)
    {
        var audit = http.GetAdminAudit();
        audit.Target["feedbackId"] = feedbackId;
        var (input, error) = await AdminResults.ReadAsync<ReviewInput>(http.Request);
        if (error is not null)
        {
            return AdminResults.Error(error);
        }

        audit.ChangedFields = input!.Note is null ? ["cause", "status"] : ["cause", "note", "status"];
        return AdminResults.Ok(await review.ReviewAsync(feedbackId, input.Cause ?? "", input.Note, http.GetAdminCaller().Actor, http.RequestAborted));
    }

    private static async Task<IResult> PromoteAsync(HttpContext http, IFeedbackReview review, Guid feedbackId)
    {
        var audit = http.GetAdminAudit();
        audit.Target["feedbackId"] = feedbackId;
        var (input, error) = await AdminResults.ReadAsync<PromoteInput>(http.Request);
        if (error is not null)
        {
            return AdminResults.Error(error);
        }

        var promotion = await review.PromoteAsync(
            feedbackId,
            new(input!.Target ?? "", input.Question ?? "", input.Sql, input.Spec?.ToJsonString(), input.ExpectedTier, input.Language ?? "", input.Tags ?? []),
            http.GetAdminCaller().Actor,
            http.RequestAborted);
        audit.Target["promotionId"] = promotion.PromotionId;
        audit.Target["target"] = promotion.Target;
        http.Response.Headers.Location = $"{AdminPipeline.Prefix}/promotions/{promotion.PromotionId:D}";
        return AdminResults.Ok(promotion, StatusCodes.Status201Created);
    }

    private static async Task<IResult> ListPromotionsAsync(IFeedbackReview review, string? status, string? target, string? page, string? pageSize, CancellationToken ct)
    {
        if (AdminResults.Paging(page, pageSize, out var number, out var size) is { } error)
        {
            return AdminResults.Error(error);
        }

        return AdminResults.Ok(await review.ListPromotionsAsync(status, target, number, size, ct));
    }

    private static async Task<IResult> GetPromotionAsync(HttpContext http, IFeedbackReview review, Guid promotionId)
    {
        http.GetAdminAudit().Target["promotionId"] = promotionId;
        return AdminResults.Ok(await review.GetPromotionAsync(promotionId, http.RequestAborted));
    }

    private static async Task<IResult> ListExamplesAsync(IExampleAdmin examples, string? status, string? page, string? pageSize, CancellationToken ct)
    {
        if (AdminResults.Paging(page, pageSize, out var number, out var size) is { } error)
        {
            return AdminResults.Error(error);
        }

        return AdminResults.Ok(await examples.ListAsync(status, number, size, ct));
    }

    private static async Task<IResult> AddExampleAsync(HttpContext http, IExampleAdmin examples, ITenantRegistry tenants)
    {
        var (input, error) = await AdminResults.ReadAsync<ExampleBody>(http.Request);
        if (error is not null)
        {
            return AdminResults.Error(error);
        }

        TenantContext? tenant = null;
        if (!string.IsNullOrEmpty(input!.ValidateTenantId))
        {
            http.GetAdminAudit().Target["validateTenantId"] = input.ValidateTenantId;
            tenant = AdminCatalogueEndpoints.TenantOf(tenants, input.ValidateTenantId);
        }

        try
        {
            var stored = await examples.AddAsync(
                new(input.Question ?? "", input.Language ?? "", input.Sql ?? "", input.Tags ?? []), tenant, http.GetAdminCaller().Actor, http.RequestAborted);
            http.GetAdminAudit().Target["exampleId"] = stored.ExampleId;
            http.Response.Headers.Location = $"{AdminPipeline.Prefix}/examples?status=active";
            return AdminResults.Ok(stored, StatusCodes.Status201Created);
        }
        catch (TenantDbUnavailableException)
        {
            return AdminResults.Error(new ApiError(
                StatusCodes.Status503ServiceUnavailable, TenantDbUnavailableException.ErrorCode, "The database of the tenant cannot be reached; nothing was stored."));
        }
    }

    private static async Task<IResult> SetExampleStatusAsync(HttpContext http, IExampleAdmin examples, Guid exampleId)
    {
        var audit = http.GetAdminAudit();
        audit.Target["exampleId"] = exampleId;
        var (input, error) = await AdminResults.ReadAsync<ExampleStatusInput>(http.Request);
        if (error is not null)
        {
            return AdminResults.Error(error);
        }

        audit.ChangedFields = ["status"];
        return AdminResults.Ok(await examples.SetStatusAsync(exampleId, input!.Status ?? "", http.GetAdminCaller().Actor, http.RequestAborted));
    }

    private static DateTimeOffset? TimeOf(string? text, string field, List<FieldIssue> issues)
    {
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var value))
        {
            return value;
        }

        issues.Add(new(field, "must be an ISO-8601 date or time"));
        return null;
    }
}

/// <summary>The body of <c>POST /admin/v1/feedback/{id}/review</c>.</summary>
/// <param name="Cause">One of BR-ADM-E14-19: wrong_data, wrong_interpretation, should_have_clarified, wrong_refusal, slow, format_or_display, missing_report, no_issue, other.</param>
/// <param name="Note">At most 2,000 characters.</param>
internal sealed record ReviewInput(string? Cause, string? Note);

/// <summary>The body of <c>POST /admin/v1/feedback/{id}/promote</c>.</summary>
/// <param name="Target">example or golden.</param>
/// <param name="Question">The question as a user would ask it, without literal values of the tenant.</param>
/// <param name="Sql">The corrected SQL: required for example; it must pass the guard.</param>
/// <param name="Spec">For golden instead of sql: the Tier 1 report call or Tier 2 metric spec.</param>
/// <param name="ExpectedTier">1-3 for golden; 3 or none for example.</param>
/// <param name="Language">en, hi or hinglish.</param>
/// <param name="Tags">At most 10.</param>
internal sealed record PromoteInput(string? Target, string? Question, string? Sql, JsonObject? Spec, int? ExpectedTier, string? Language, IReadOnlyList<string>? Tags);

/// <summary>The body of <c>POST /admin/v1/examples</c>.</summary>
/// <param name="ValidateTenantId">Describe the SQL on the database of this tenant (tn_...) as well.</param>
internal sealed record ExampleBody(string? Question, string? Language, string? Sql, IReadOnlyList<string>? Tags, string? ValidateTenantId);

/// <summary>The body of <c>PATCH /admin/v1/examples/{id}</c>.</summary>
/// <param name="Status">active or retired.</param>
internal sealed record ExampleStatusInput(string? Status);
