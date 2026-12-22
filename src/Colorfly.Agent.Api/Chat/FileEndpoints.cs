using System.Net.Mime;
using Colorfly.Agent.Core.Audit;
using Colorfly.Agent.Core.Conversations;
using Colorfly.Agent.Core.Exports;
using Colorfly.Agent.Core.Runs.Events;

namespace Colorfly.Agent.Api.Chat;

/// <summary><c>GET /v1/files/{fileId}</c>: the download behind a <c>colorfly.file</c> (UC-EXP-03).</summary>
internal static class FileEndpoints
{
    public const string DownloadFile = "downloadFile";
    private static readonly TimeSpan AuditTime = TimeSpan.FromSeconds(5);

    public static void MapFiles(this IEndpointRouteBuilder endpoints) =>
        endpoints.MapGet("/files/{fileId}", DownloadAsync)
            .WithName(DownloadFile)
            .WithTags("Files")
            .WithSummary("Download a file of an answer")
            .WithDescription("Only for the user who asked for it. 404 is the same for a file that is unknown, expired, deleted or of somebody else. 429 has a Retry-After header.")
            .Produces<Stream>(StatusCodes.Status200OK, MediaTypeOf(FileFormat.Xlsx), MediaTypeOf(FileFormat.Csv))
            .ProducesErrors(401, 403, 404, 429, 500);

    private static async Task DownloadAsync(
        HttpContext http, string fileId, RateLimits limits, IFileDownloads files, IAuditLog audit, SecurityEvents events, ChatTelemetry telemetry)
    {
        var caller = http.GetCaller();
        if (limits.TryCall(caller) is { } hit)
        {
            await RunEndpoints.RefuseAsync(http, caller, hit, events, telemetry);
            return;
        }

        FileDownload file;
        try
        {
            file = await files.OpenAsync(caller, fileId, http.RequestAborted);
        }
        catch (NotFoundException)
        {
            await ApiError.NotFound.WriteAsync(http);
            return;
        }

        await using var content = file.Content;
        using (var limit = new CancellationTokenSource(AuditTime))
        {
            await audit.WriteEventAsync(
                new AuditEvent("file.downloaded", caller.UserId, AuditOutcome.Succeeded)
                {
                    TenantId = caller.TenantId,
                    RunId = file.RunId,
                    Payload = new Dictionary<string, object?> { ["fileId"] = fileId, ["channel"] = "chat", ["sizeBytes"] = file.Size },
                },
                limit.Token);
        }

        var headers = http.Response.Headers;
        headers.ContentType = file.Mime;
        headers.ContentDisposition = $"attachment; filename=\"{file.Name}\""; // an ASCII name of our own (FR-EXP-010)
        headers.ContentLength = file.Size;
        headers.CacheControl = "private, no-store";
        headers.XContentTypeOptions = "nosniff";
        headers["Referrer-Policy"] = "no-referrer";
        await content.CopyToAsync(http.Response.Body, http.RequestAborted);
    }

    private static string MediaTypeOf(FileFormat format) => new ContentType(ExportFileName.MimeOf(format)).MediaType;
}
