using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Colorfly.Agent.Api.Chat;
using Colorfly.Agent.Core.Admin;
using Colorfly.Agent.Core.Tenancy;

namespace Colorfly.Agent.Api.Admin;

/// <summary>
/// The tenant routes of the admin API (E02 §5.3, E14 §3.2). They call the same <see cref="ITenantAdmin"/> as
/// <c>colorfly-admin tenant ...</c>, so both give the same registry rows and audit events (FR-TEN-007). Secrets appear
/// only in the answers of POST and of the rotation.
/// </summary>
internal static class AdminTenantEndpoints
{
    private const string Area = "tenant";
    private const string Tag = "Tenants";

    /// <summary>Keys of PATCH <c>settings</c> that the registry can change today (E02 §6.2).</summary>
    private static readonly string[] SettingKeys =
        [.. new[] { "budget.monthlyUsd", "evalSnapshotId", "delivery.channels", "delivery.whatsappMode", "delivery.whatsappAllowPii" }
            .Union(TenantSettingKeys.All, StringComparer.Ordinal)];

    public static void MapAdminTenants(this RouteGroupBuilder admin)
    {
        admin.MapPost("/tenants", CreateAsync)
            .AdminAction(Area, "create", "Register a tenant; the secret is in this answer only")
            .Accepts<AddTenantInput>("application/json")
            .Produces<TenantCreatedView>(StatusCodes.Status201Created)
            .AdminErrors(400, 409, 422, 503)
            .WithMetadata(new OneTimeFieldsMetadata("secret"));
        admin.MapGet("/tenants", ListAsync)
            .AdminAction(Area, "list", "List the tenants, paged")
            .Produces<AdminPage<TenantSummaryView>>()
            .AdminErrors(400, 503);
        admin.MapGet("/tenants/{identifier}", GetAsync)
            .AdminAction(Area, "get", "Show a tenant without password and secrets; ETag is its row version")
            .Produces<TenantDetailView>()
            .AdminErrors(404, 503);
        admin.MapPatch("/tenants/{identifier}", UpdateAsync)
            .AdminAction(Area, "update", "Change fields of a tenant; If-Match makes it conditional")
            .Accepts<UpdateTenantInput>("application/json")
            .Produces<TenantDetailView>()
            .AdminErrors(400, 404, 409, 412, 422, 503);
        admin.MapPost("/tenants/{identifier}/enable", EnableAsync)
            .AdminAction(Area, "enable", "Test the connection and enable a tenant")
            .Accepts<EnableInput>("application/json")
            .Produces<StatusView>()
            .AdminErrors(400, 404, 409, 422, 503);
        admin.MapPost("/tenants/{identifier}/disable", DisableAsync)
            .AdminAction(Area, "disable", "Refuse new requests of a tenant")
            .Accepts<DisableInput>("application/json")
            .Produces<StatusView>()
            .AdminErrors(400, 404, 409, 503);
        admin.MapDelete("/tenants/{identifier}", DeleteAsync)
            .AdminAction(Area, "delete", "Delete a tenant for good; confirm must repeat the identifier")
            .Produces(StatusCodes.Status204NoContent)
            .AdminErrors(400, 404, 409, 503);
        admin.MapPost("/tenants/{identifier}/secret/rotate", RotateAsync)
            .AdminAction(Area, "rotate_secret", "Create a new secret; it is in this answer only")
            .Accepts<RotateInput>("application/json")
            .Produces<SecretRotatedView>()
            .AdminErrors(400, 404, 409, 503)
            .WithMetadata(new OneTimeFieldsMetadata("secret"));
        admin.MapPost("/tenants/{identifier}/secret/revoke", RevokeAsync)
            .AdminAction(Area, "revoke_secret", "Make the previous secret invalid at once")
            .Produces<RevokedView>()
            .AdminErrors(404, 409, 503);
        admin.MapPost("/tenants/{identifier}/test", TestAsync)
            .AdminAction(Area, "test", "Test the connection to the database of a tenant")
            .Accepts<TestInput>("application/json")
            .Produces<TestView>()
            .AdminErrors(400, 404, 409, 503);
    }

    private static async Task<IResult> CreateAsync(HttpContext http, ITenantAdmin admin)
    {
        var (input, error) = await AdminResults.ReadAsync<AddTenantInput>(http.Request);
        if (error is not null)
        {
            return AdminResults.Error(error);
        }

        if (input!.Settings is not null)
        {
            return AdminResults.Error(AdminResults.Invalid("settings", "set them with PATCH once the tenant exists, as the CLI does"));
        }

        if (ParseEncrypt(input.Encrypt) is not { } encrypt)
        {
            return AdminResults.Error(AdminResults.Invalid("encrypt", "must be Strict or Mandatory"));
        }

        var created = await admin.AddAsync(
            new AddTenant
            {
                Name = input.Name ?? "",
                Host = input.Host ?? "",
                Port = input.Port ?? 1433,
                Database = input.Database ?? "",
                Username = input.Username ?? "",
                Password = new SensitiveText(input.Password ?? ""),
                Encrypt = encrypt,
                HostNameInCertificate = input.HostNameInCertificate,
                SkipTest = input.SkipTest ?? false,
            },
            http.GetAdminCaller().Actor,
            http.RequestAborted);
        http.GetAdminAudit().Target["identifier"] = created.Identifier;
        http.Response.Headers.Location = $"{AdminPipeline.Prefix}/tenants/{created.Identifier}";
        return AdminResults.Ok(
            new TenantCreatedView(created.Identifier, created.Secret.Reveal(), created.Status.ToString(), TestView.Of(created.Test)), StatusCodes.Status201Created);
    }

    private static async Task<IResult> ListAsync(HttpContext http, ITenantAdmin admin, string? status, string? page, string? pageSize)
    {
        if (AdminResults.Paging(page, pageSize, out var number, out var size) is { } error)
        {
            return AdminResults.Error(error);
        }

        TenantStatusFilter filter;
        if (string.IsNullOrEmpty(status))
        {
            filter = TenantStatusFilter.NotDeleted;
        }
        else if (status is "Enabled" or "Disabled" or "Deleted" or "all")
        {
            filter = Enum.Parse<TenantStatusFilter>(status, ignoreCase: true);
        }
        else
        {
            return AdminResults.Error(AdminResults.Invalid("status", "must be Enabled, Disabled, Deleted or all"));
        }

        var tenants = await admin.ListAsync(filter, http.RequestAborted);
        var views = tenants.Select(t => new TenantSummaryView(
            t.Identifier, t.Name, t.Status.ToString(), t.Host, t.Database, t.LastTestAt is null ? null : new LastTestView(t.LastTestAt, t.LastTestOverall?.ToString()), t.CreatedAt)).ToList();
        return AdminResults.Ok(AdminPaging.Of(views, number, size));
    }

    private static async Task<IResult> GetAsync(HttpContext http, ITenantAdmin admin, string identifier)
    {
        http.GetAdminAudit().Target["identifier"] = identifier;
        var tenant = await admin.GetAsync(identifier, http.RequestAborted);
        return Detail(http, tenant);
    }

    private static async Task<IResult> UpdateAsync(HttpContext http, ITenantAdmin admin, string identifier)
    {
        http.GetAdminAudit().Target["identifier"] = identifier;
        long? expected = null;
        if (http.Request.Headers.IfMatch is [{ } ifMatch])
        {
            if (!TryParseEtag(ifMatch, out var version))
            {
                return AdminResults.Error(AdminResults.Invalid("If-Match", "must be the ETag of GET, a row version in quotes"));
            }

            expected = version;
        }

        var (input, error) = await AdminResults.ReadAsync<UpdateTenantInput>(http.Request);
        if (error is not null)
        {
            return AdminResults.Error(error);
        }

        if (ReadSettings(input!.Settings, out var settings) is { } settingsError)
        {
            return AdminResults.Error(settingsError);
        }

        SqlEncryptMode? encrypt = null;
        if (input.Encrypt is not null && (encrypt = ParseEncrypt(input.Encrypt)) is null)
        {
            return AdminResults.Error(AdminResults.Invalid("encrypt", "must be Strict or Mandatory"));
        }

        var updated = await admin.UpdateAsync(
            identifier,
            new UpdateTenant
            {
                Name = input.Name,
                Host = input.Host,
                Port = input.Port,
                Database = input.Database,
                Username = input.Username,
                Password = input.Password is null ? null : new SensitiveText(input.Password),
                Encrypt = encrypt,
                HostNameInCertificate = input.HostNameInCertificate,
                MonthlyBudgetUsd = settings.Budget,
                EvalSnapshotId = settings.EvalSnapshot,
                DeliveryChannels = settings.Channels,
                WhatsAppMode = settings.WhatsAppMode,
                WhatsAppAllowPii = settings.WhatsAppAllowPii,
                Settings = settings.Others,
                Unset = settings.Unset,
                SkipTest = input.SkipTest ?? false,
            },
            expected,
            http.GetAdminCaller().Actor,
            http.RequestAborted);
        http.GetAdminAudit().ChangedFields = updated.ChangedFields;
        if (updated.ChangedFields.Count == 0)
        {
            http.GetAdminAudit().Outcome = Core.Audit.AuditOutcome.NoOp;
        }

        return Detail(http, updated.Tenant);
    }

    private static async Task<IResult> EnableAsync(HttpContext http, ITenantAdmin admin, string identifier)
    {
        http.GetAdminAudit().Target["identifier"] = identifier;
        var (input, error) = await AdminResults.ReadAsync<EnableInput>(http.Request, optional: true);
        if (error is not null)
        {
            return AdminResults.Error(error);
        }

        var skipTest = input?.SkipTest ?? false;
        var tenant = await admin.SetStatusAsync(identifier, TenantStatus.Enabled, null, skipTest, http.GetAdminCaller().Actor, http.RequestAborted);
        return AdminResults.Ok(new StatusView(tenant.Status.ToString(), skipTest ? null : TestView.Of(tenant.LastTest)));
    }

    private static async Task<IResult> DisableAsync(HttpContext http, ITenantAdmin admin, string identifier)
    {
        http.GetAdminAudit().Target["identifier"] = identifier;
        var (input, error) = await AdminResults.ReadAsync<DisableInput>(http.Request, optional: true);
        if (error is not null)
        {
            return AdminResults.Error(error);
        }

        var tenant = await admin.SetStatusAsync(identifier, TenantStatus.Disabled, input?.Reason, false, http.GetAdminCaller().Actor, http.RequestAborted);
        return AdminResults.Ok(new StatusView(tenant.Status.ToString(), null));
    }

    private static async Task<IResult> DeleteAsync(HttpContext http, ITenantAdmin admin, string identifier, string? confirm)
    {
        http.GetAdminAudit().Target["identifier"] = identifier;
        await admin.DeleteAsync(identifier, confirm, http.GetAdminCaller().Actor, http.RequestAborted);
        return Results.NoContent();
    }

    private static async Task<IResult> RotateAsync(HttpContext http, ITenantAdmin admin, string identifier)
    {
        http.GetAdminAudit().Target["identifier"] = identifier;
        var (input, error) = await AdminResults.ReadAsync<RotateInput>(http.Request, optional: true);
        if (error is not null)
        {
            return AdminResults.Error(error);
        }

        var rotated = await admin.RotateSecretAsync(identifier, input?.GraceDays, http.GetAdminCaller().Actor, http.RequestAborted);
        return AdminResults.Ok(new SecretRotatedView(rotated.Secret.Reveal(), rotated.PreviousValidUntil));
    }

    private static async Task<IResult> RevokeAsync(HttpContext http, ITenantAdmin admin, string identifier)
    {
        http.GetAdminAudit().Target["identifier"] = identifier;
        var revoked = await admin.RevokePreviousSecretAsync(identifier, http.GetAdminCaller().Actor, http.RequestAborted);
        if (!revoked)
        {
            http.GetAdminAudit().Outcome = Core.Audit.AuditOutcome.NoOp;
        }

        return AdminResults.Ok(new RevokedView(revoked));
    }

    private static async Task<IResult> TestAsync(HttpContext http, ITenantAdmin admin, string identifier)
    {
        http.GetAdminAudit().Target["identifier"] = identifier;
        var (input, error) = await AdminResults.ReadAsync<TestInput>(http.Request, optional: true);
        if (error is not null)
        {
            return AdminResults.Error(error);
        }

        TimeSpan? budget = input?.TimeoutSeconds is { } seconds ? TimeSpan.FromSeconds(seconds) : null;
        var report = await admin.TestAsync(identifier, budget, http.GetAdminCaller().Actor, http.RequestAborted);
        return AdminResults.Ok(TestView.Of(report));
    }

    private static IResult Detail(HttpContext http, TenantDetail tenant)
    {
        http.Response.Headers.ETag = Etag(tenant.RowVersion);
        return AdminResults.Ok(TenantDetailView.Of(tenant));
    }

    private static string Etag(long rowVersion) => string.Create(CultureInfo.InvariantCulture, $"\"{rowVersion}\"");

    private static bool TryParseEtag(string value, out long version)
    {
        version = 0;
        var text = value.Trim();
        if (text.StartsWith("W/", StringComparison.Ordinal))
        {
            text = text[2..];
        }

        return text is ['"', .. var inner, '"'] && long.TryParse(inner, NumberStyles.None, CultureInfo.InvariantCulture, out version);
    }

    private static SqlEncryptMode? ParseEncrypt(string? value) => value switch
    {
        "Strict" => SqlEncryptMode.Strict,
        "Mandatory" => SqlEncryptMode.Mandatory,
        _ => null,
    };

    /// <summary>A merge patch of the settings with the keys of E02 §6.2 that can be changed; any other key is refused (BR-TEN-E02-06).</summary>
    private static ApiError? ReadSettings(JsonObject? settings, out SettingsPatch patch)
    {
        patch = new SettingsPatch();
        if (settings is null)
        {
            return null;
        }

        var issues = new List<FieldIssue>();
        foreach (var (name, value) in settings)
        {
            if (!SettingKeys.Contains(name, StringComparer.Ordinal))
            {
                issues.Add(new($"settings.{name}", $"is not a setting that can be changed; these can: {string.Join(", ", SettingKeys)}"));
                continue;
            }

            try
            {
                switch (name)
                {
                    case "budget.monthlyUsd":
                        patch = patch with { Budget = value!.GetValue<decimal>() };
                        break;
                    case "evalSnapshotId":
                        patch = patch with { EvalSnapshot = value?.GetValue<string>() ?? "" };
                        break;
                    case "delivery.channels":
                        patch = patch with { Channels = [.. value!.AsArray().Select(channel => channel!.GetValue<string>())] };
                        break;
                    case "delivery.whatsappMode":
                        patch = patch with { WhatsAppMode = value!.GetValue<string>() };
                        break;
                    case "delivery.whatsappAllowPii":
                        patch = patch with { WhatsAppAllowPii = value!.GetValue<bool>() };
                        break;

                    // The other keys of E02 §6.2 as the CLI takes them; the rules of TenantSettingRules check them. Null gives the default back.
                    case var _ when value is null:
                        patch = patch with { Unset = [.. patch.Unset, name] };
                        break;
                    default:
                        var text = value is JsonArray items ? string.Join(',', items.Select(item => item!.GetValue<string>())) : value.ToJsonString().Trim('"');
                        patch = patch with { Others = [.. patch.Others, new(name, text)] };
                        break;
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or FormatException or NullReferenceException or JsonException)
            {
                issues.Add(new($"settings.{name}", "has the wrong type"));
            }
        }

        return issues.Count == 0 ? null : ApiError.Invalid(issues);
    }

    private sealed record SettingsPatch(
        decimal? Budget = null, string? EvalSnapshot = null, IReadOnlyList<string>? Channels = null, string? WhatsAppMode = null, bool? WhatsAppAllowPii = null)
    {
        public IReadOnlyList<KeyValuePair<string, string>> Others { get; init; } = [];

        public IReadOnlyList<string> Unset { get; init; } = [];
    }
}

/// <summary>POST <c>/admin/v1/tenants</c> (E02 §5.3). The password is never logged or stored in plain text (BR-TEN-E02-04).</summary>
internal sealed record AddTenantInput(
    string? Name,
    string? Host,
    int? Port,
    string? Database,
    string? Username,
    string? Password,
    string? Encrypt,
    string? HostNameInCertificate,
    JsonObject? Settings,
    bool? SkipTest);

/// <summary>PATCH <c>/admin/v1/tenants/{identifier}</c>: fields that are missing or null stay as they are.</summary>
internal sealed record UpdateTenantInput(
    string? Name,
    string? Host,
    int? Port,
    string? Database,
    string? Username,
    string? Password,
    string? Encrypt,
    string? HostNameInCertificate,
    JsonObject? Settings,
    bool? SkipTest);

internal sealed record EnableInput(bool? SkipTest);

internal sealed record DisableInput(string? Reason);

internal sealed record RotateInput(int? GraceDays);

internal sealed record TestInput(int? TimeoutSeconds);

internal sealed record TenantCreatedView(string Identifier, string? Secret, string Status, TestView? Test);

internal sealed record LastTestView(DateTimeOffset? At, string? Overall);

internal sealed record TenantSummaryView(string Identifier, string Name, string Status, string Host, string Database, LastTestView? LastTest, DateTimeOffset CreatedAt);

internal sealed record StatusView(string Status, TestView? Test);

internal sealed record SecretRotatedView(string? Secret, DateTimeOffset? PreviousValidUntil);

internal sealed record RevokedView(bool Revoked);

internal sealed record CheckView(string Name, string Status, string Detail, long DurationMs);

internal sealed record TestView(string Overall, IReadOnlyList<CheckView> Checks, string? ServerVersion, string? Edition, long DurationMs, DateTimeOffset? At, string? RunBy)
{
    public static TestView? Of(ConnectionTestReport? report) => report is null
        ? null
        : new(
            report.Overall.ToString(),
            [.. report.Checks.Select(c => new CheckView(c.Name, c.Status.ToString(), c.Detail, c.DurationMs))],
            report.ServerVersion,
            report.Edition,
            report.DurationMs,
            report.AtUtc,
            report.RunBy);
}

/// <summary>Everything about a tenant that is not secret (E02 §5.2 <c>show</c>).</summary>
internal sealed record TenantDetailView(
    Guid TenantId,
    string Identifier,
    string Name,
    string Status,
    string? StatusReason,
    string Host,
    int Port,
    string Database,
    string Username,
    string Encrypt,
    string? HostNameInCertificate,
    TenantSettings Settings,
    DateTimeOffset? SecretSetAt,
    DateTimeOffset? PreviousValidUntil,
    TestView? LastTest,
    string? Breaker,
    DateTimeOffset CreatedAt,
    string CreatedBy,
    DateTimeOffset UpdatedAt,
    string UpdatedBy,
    DateTimeOffset? DeletedAt,
    long RowVersion)
{
    public static TenantDetailView Of(TenantDetail t) => new(
        t.TenantId, t.Identifier, t.Name, t.Status.ToString(), t.StatusReason, t.Host, t.Port, t.Database, t.Username, t.Encrypt.ToString(),
        t.HostNameInCertificate, t.Settings, t.SecretSetAt, t.PreviousValidUntil, TestView.Of(t.LastTest), t.Breaker?.ToString(), t.CreatedAt,
        t.CreatedBy, t.UpdatedAt, t.UpdatedBy, t.DeletedAt, t.RowVersion);
}
