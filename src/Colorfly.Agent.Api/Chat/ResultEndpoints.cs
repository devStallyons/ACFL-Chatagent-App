using System.Globalization;
using System.Text.Json.Nodes;
using Colorfly.Agent.Core.Answers;
using Colorfly.Agent.Core.Conversations;
using Colorfly.Agent.Core.Results;
using Colorfly.Agent.Core.Runs.Events;
using Microsoft.OpenApi;

namespace Colorfly.Agent.Api.Chat;

/// <summary>
/// <c>GET /v1/results/{handle}?page=&amp;pageSize=</c>: more rows of a <c>colorfly.table</c> (UC-ANS-03, FR-ANS-002). Pages
/// count from 1, as in E08 §3.2 and AC-E08-04/06. A handle that is unknown, expired or of somebody else gives the same 404.
/// </summary>
internal static class ResultEndpoints
{
    public const string GetResultPage = "getResultPage";

    private const int DefaultPageSize = 200;

    public static void MapResults(this IEndpointRouteBuilder endpoints) =>
        endpoints.MapGet("/results/{handle}", PageAsync)
            .WithName(GetResultPage)
            .WithTags("Results")
            .WithSummary("Read a page of the stored result of a table")
            .WithDescription("The value of a colorfly.table event (contracts/events/colorfly.table.v1.json) with the rows of the page, read from the stored result without a new query. A page behind the last one has no rows and hasMore false. Personal data is masked for the role of this request. 404 is the same for a result that is unknown, expired or of somebody else. 429 has a Retry-After header.")
            .Produces<JsonObject>(StatusCodes.Status200OK) // the event schema is the contract; a generated one would be a second
            .ProducesErrors(400, 401, 403, 404, 429, 500);

    /// <summary>The query parameters for the description; the endpoint reads them as text, to answer every wrong value with <c>VALIDATION_FAILED</c>.</summary>
    internal static void DescribePaging(OpenApiOperation operation)
    {
        foreach (var parameter in operation.Parameters?.OfType<OpenApiParameter>() ?? [])
        {
            switch (parameter.Name)
            {
                case "page":
                    parameter.Description = "Page number, from 1; 1 when missing.";
                    parameter.Schema = new OpenApiSchema { Type = JsonSchemaType.Integer, Minimum = "1", Default = 1 };
                    break;
                case "pageSize":
                    parameter.Description = string.Create(CultureInfo.InvariantCulture, $"Rows per page, 1 to {IResultStore.MaxPageSize}; {DefaultPageSize} when missing.");
                    parameter.Schema = new OpenApiSchema
                    {
                        Type = JsonSchemaType.Integer, Minimum = "1", Maximum = IResultStore.MaxPageSize.ToString(CultureInfo.InvariantCulture), Default = DefaultPageSize,
                    };
                    break;
            }
        }
    }

    private static async Task PageAsync(
        HttpContext http, string handle, string? page, string? pageSize, RateLimits limits, ResultPages pages, SecurityEvents events, ChatTelemetry telemetry)
    {
        var caller = http.GetCaller();
        if (limits.TryCall(caller) is { } hit)
        {
            await RunEndpoints.RefuseAsync(http, caller, hit, events, telemetry);
            return;
        }

        var number = NumberOf(page, 1, int.MaxValue, 1);
        var size = NumberOf(pageSize, 1, IResultStore.MaxPageSize, DefaultPageSize);
        if (number is null || size is null)
        {
            await ApiError.Invalid([
                .. number is null ? [new FieldIssue("page", "must be a whole number from 1")] : Array.Empty<FieldIssue>(),
                .. size is null ? [new FieldIssue("pageSize", string.Create(CultureInfo.InvariantCulture, $"must be a whole number from 1 to {IResultStore.MaxPageSize}"))] : Array.Empty<FieldIssue>()])
                .WriteAsync(http);
            return;
        }

        TablePart table;
        try
        {
            table = await pages.ReadAsync(caller, handle, number.Value, size.Value, http.RequestAborted);
        }
        catch (NotFoundException)
        {
            await ApiError.NotFound.WriteAsync(http);
            return;
        }

        http.Response.Headers.CacheControl = "private, no-store";
        await http.Response.WriteAsJsonAsync(table, table.GetType(), RunEventStream.PartJson, http.RequestAborted);
    }

    private static int? NumberOf(string? text, int min, int max, int missing) =>
        text is null ? missing
        : int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value >= min && value <= max ? value
        : null;
}
