using Colorfly.Agent.Api.Hosting;
using Colorfly.Agent.Infrastructure.Admin;
using Microsoft.Extensions.Options;
using Microsoft.OpenApi;

namespace Colorfly.Agent.Api.Admin;

/// <summary>
/// The admin API <c>/admin/v1</c> (E14 §5.1) on the admin listener only. Later route groups add a <c>Map...</c>
/// call in <see cref="MapAdminApi"/>: authentication, the IP allow-list, paging, <c>Idempotency-Key</c>, the error body and
/// one audit row per call come from <see cref="AdminPipeline"/> and <see cref="AdminErrorFilter"/>.
/// </summary>
public static class AdminApiExtensions
{
    internal const string DocumentName = "admin";

    /// <summary>Needs <c>AddTenantRegistry</c> and <c>AddChatApi</c> (for <c>Api:TrustedProxies</c>).</summary>
    public static WebApplicationBuilder AddAdminApi(this WebApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Services.AddAdministration(builder.Configuration, pepperRequired: !builder.Environment.IsDevelopment());
        builder.Services.AddSingleton<AdminLoginGuard>();
        builder.Services.AddSingleton<AdminPipeline>();
        builder.Services.AddSingleton<AdminErrorFilter>();
        builder.Services.AddAdminJobs(builder.Configuration, sp => sp.GetRequiredService<InstanceStartup>().Completed);
        builder.Services.AddOpenApi(DocumentName, options =>
        {
            options.ShouldInclude = api => api.RelativePath?.StartsWith("admin/v1/", StringComparison.Ordinal) == true;
            options.AddDocumentTransformer((document, _, _) =>
            {
                Describe(document);
                return Task.CompletedTask;
            });
        });
        return builder;
    }

    public static void MapAdminApi(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        var adminPort = app.Services.GetRequiredService<IOptions<ListenerOptions>>().Value.AdminPort;
        app.UseWhen(
            http => http.Connection.LocalPort == adminPort && http.Request.Path.StartsWithSegments(AdminPipeline.Prefix),
            branch => branch.UseMiddleware<AdminPipeline>());

        var admin = app.MapListeners(AgentListeners.Admin).MapGroup(AdminPipeline.Prefix).AddEndpointFilter<RouteGroupBuilder, AdminErrorFilter>();
        admin.MapAdminTenants();
        admin.MapAdminJobs();
        admin.MapAdminCatalogue();
        admin.MapAdminContacts();
        admin.MapAdminUsers();
        admin.MapAdminRolePolicy();
        admin.MapAdminAliases();
        admin.MapAdminFeedback();
        admin.MapAdminDrafts();
    }

    private static void Describe(OpenApiDocument document)
    {
        const string Key = "adminKey";
        document.Info = new OpenApiInfo
        {
            Title = "Colorfly AI reporting agent: admin API",
            Version = "1.0.0",
            Description = "Admin listener only (E14). Every call needs an admin key from an address in Admin:AllowedCidrs (403 with an empty body otherwise). "
                + "Mutating calls take an optional Idempotency-Key: a repetition within 24 h gets the first answer, with fields shown once (secrets) as null. "
                + "Lists take page (from 1) and pageSize (1-200, default 50). Every answer has Cache-Control: no-store.",
        };
        document.Servers = [];
        document.Components ??= new OpenApiComponents();
        document.Components.SecuritySchemes = new Dictionary<string, IOpenApiSecurityScheme>
        {
            [Key] = new OpenApiSecurityScheme
            {
                Type = SecuritySchemeType.Http,
                Scheme = "bearer",
                Description = "An admin key: ak_, 8 letters and digits, _ and 43 base64url characters. Made by colorfly-admin admin-key create.",
            },
        };
        document.Security = [new OpenApiSecurityRequirement { [new OpenApiSecuritySchemeReference(Key, document)] = [] }];
    }
}
