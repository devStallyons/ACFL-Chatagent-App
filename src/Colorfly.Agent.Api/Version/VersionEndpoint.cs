using Colorfly.Agent.Api.Hosting;
using Colorfly.Agent.Core.Catalogues;
using Colorfly.Agent.Core.Hosting;
using Colorfly.Agent.Core.Llm;
using Microsoft.Extensions.Options;

namespace Colorfly.Agent.Api.Version;

/// <summary><c>GET /version</c> on the public listener (E01 §5.1).</summary>
public static class VersionEndpoint
{
    public static void MapAgentVersion(this IEndpointRouteBuilder endpoints) =>
        endpoints.MapListeners(AgentListeners.Public).MapGet("/version", (IBuildInfo build, IDataFileVersions data, IOptions<LlmOptions> llm, HttpContext http) => new VersionBody(
            build.Version,
            build.BuildSha,
            build.BuildTimeUtc.UtcDateTime,

            // A published version once one is in use (E06 §7.3), otherwise the hash of the folder of the image.
            http.RequestServices.GetService<IPublishedCatalogueVersion>()?.Version ?? data.CatalogueVersion,
            data.PromptVersion,
            data.ToolsVersion,
            llm.Value.ModelInUse));

    private sealed record VersionBody(
        string Version,
        string BuildSha,
        DateTime BuildTimeUtc,
        string CatalogueVersion,
        string PromptVersion,
        string ToolsVersion,
        string Model);
}
