using Colorfly.Agent.Core.Tenancy;
using Microsoft.Data.SqlClient;

namespace Colorfly.Agent.Infrastructure.Tenancy;

/// <summary>The checks of E02 §5.5, on a connection of their own. They send nothing but SELECT statements (DATA-005).</summary>
internal sealed class TenantConnectionTester(
    RegistryStore store, CredentialProtector protector, TimeProvider time, IReferencedObjects catalogue) : ITenantConnectionTester
{
    private const ConnectionCheckStatus Pass = ConnectionCheckStatus.Pass;
    private const ConnectionCheckStatus Warn = ConnectionCheckStatus.Warn;
    private const ConnectionCheckStatus Fail = ConnectionCheckStatus.Fail;

    private static readonly string[] ForbiddenPermissions =
    [
        "INSERT", "UPDATE", "DELETE", "ALTER", "ALTER ANY SCHEMA", "CONTROL", "TAKE OWNERSHIP", "CREATE TABLE", "CREATE VIEW",
        "CREATE PROCEDURE", "CREATE FUNCTION", "CREATE SCHEMA", "IMPERSONATE",
    ];

    private static readonly string[] PrivilegedRoles = ["db_owner", "db_datawriter", "db_ddladmin", "db_securityadmin"];

    // DATA-009, E15 §6.3.
    private static readonly string[] UserScopeColumns =
        ["user_code", "role", "dealer_code", "mdd_code", "is_accessory", "node_level", "node_code"];

    private static readonly string[] DynamicReportViews = ["v_dynamic_report_registry", "v_dynamic_report_columns"];

    public async Task<ConnectionTestReport> TestAsync(Guid tenantId, TimeSpan budget, CancellationToken ct)
    {
        TenantRow? row;
        try
        {
            row = store.Find(tenantId);
        }
        catch (RegistryException ex)
        {
            throw new TenantAdminException(TenantAdminError.RegistryUnavailable, ex.Message);
        }

        return row switch
        {
            null => throw new TenantAdminException(TenantAdminError.NotFound, "No such tenant."),
            { Target: { } target } => await TestAsync(tenantId, target, budget, ct),
            _ => throw new TenantAdminException(TenantAdminError.Conflict, "The tenant is deleted."),
        };
    }

    /// <summary>Tests connection data that need not be in the registry yet.</summary>
    public async Task<ConnectionTestReport> TestAsync(Guid tenantId, TenantDbTarget target, TimeSpan budget, CancellationToken ct)
    {
        using var limit = new CancellationTokenSource(budget, time);
        await using var run = new ConnectionTestRun(time, limit.Token, ct);
        string? version = null;
        string? edition = null;

        await run.ConnectAsync(() => protector.TryUnprotect(tenantId, target.EncryptedPassword) is { } password
            ? TenantConnectionString.ForTest(target, password, ConnectionTestRun.CheckTimeout)
            : null);

        await run.CheckAsync("select1", async () =>
            await run.ScalarAsync("SELECT 1;") is 1 ? (Pass, "") : (Fail, "SELECT 1 gave another result"));

        await run.CheckAsync("tls", async () =>
        {
            // A tenant that trusts its server certificate (client decision of 2026-12-17) is encrypted but not protected
            // against a server that pretends to be it: that stays visible as a warning on every test.
            var (status, enforced) = target.TrustServerCertificate
                ? (Warn, $"the client enforces encryption ({target.Encrypt}), but the server certificate is not checked (trustServerCertificate)")
                : (Pass, $"the client enforces encryption ({target.Encrypt}) and checks the certificate");
            try
            {
                var option = await run.ScalarAsync("SELECT encrypt_option FROM sys.dm_exec_connections WHERE session_id = @@SPID;") as string;
                return string.Equals(option, "TRUE", StringComparison.OrdinalIgnoreCase) ? (status, enforced) : (Fail, "the connection is not encrypted");
            }
            catch (SqlException ex) when (ex.Number is 297 or 300 or 371)
            {
                // Reading this view needs a server permission, which a read-only login rightly does not have.
                return (status, $"{enforced}; the login may not read the server's own view");
            }
        });

        await run.CheckAsync("serverVersion", async () =>
        {
            var row = await run.RowsAsync(
                "SELECT CONVERT(nvarchar(128), SERVERPROPERTY('ProductVersion')), CONVERT(nvarchar(128), SERVERPROPERTY('Edition'));");
            (version, edition) = (row[0][0] as string, row[0][1] as string);
            return target.Encrypt == SqlEncryptMode.Strict && (!Version.TryParse(version, out var parsed) || parsed.Major < 16)
                ? (Warn, "Encrypt=Strict needs SQL Server 2022 or later")
                : (Pass, version ?? "");
        });

        await run.CheckAsync("selectOnAi", async () =>
            await run.ScalarAsync("SELECT HAS_PERMS_BY_NAME(N'ai', N'SCHEMA', N'SELECT');") is 1
                ? (Pass, "")
                : (Fail, "no SELECT on schema ai, or the schema does not exist"));

        await run.CheckAsync("noWritePermissions", async () =>
        {
            var onDatabase = (await run.RowsAsync("SELECT permission_name FROM sys.fn_my_permissions(NULL, N'DATABASE');")).Select(r => (string)r[0]!);
            var onSchema = (await run.RowsAsync("SELECT permission_name FROM sys.fn_my_permissions(N'ai', N'SCHEMA');")).Select(r => (string)r[0]!);

            // EXECUTE is wrong for the whole database only: on ai it belongs to the reviewed procedures.
            var found = onDatabase.Where(p => p == "EXECUTE" || ForbiddenPermissions.Contains(p))
                .Union(onSchema.Where(p => ForbiddenPermissions.Contains(p)))
                .Order(StringComparer.Ordinal).ToList();
            return found.Count == 0 ? (Pass, "") : (Fail, $"the login has {string.Join(", ", found)}");
        });

        await run.CheckAsync("noPrivilegedRoles", async () =>
        {
            var roles = PrivilegedRoles.Append("sysadmin").ToList();
            var row = (await run.RowsAsync(
                $"SELECT {string.Join(", ", PrivilegedRoles.Select(r => $"IS_ROLEMEMBER('{r}')"))}, IS_SRVROLEMEMBER('sysadmin');"))[0];
            var member = roles.Where((_, i) => row[i] is not 0).ToList(); // NULL (unknown) is not accepted either
            return member.Count == 0 ? (Pass, "") : (Fail, $"the login is member of {string.Join(", ", member)}");
        });

        await run.CheckAsync("catalogueObjects", () => CheckCatalogueAsync(run));

        await run.CheckAsync("noAccessOutsideAi", async () =>
            await run.ScalarAsync("SELECT HAS_PERMS_BY_NAME(N'dbo', N'SCHEMA', N'SELECT');") is 1
                ? (Warn, "the login can also read schema dbo")
                : (Pass, ""));

        await run.CheckAsync("requiredViewDataFreshness", async () =>
        {
            const string missing = "ai.data_freshness missing or incomplete";
            if (!await CanSelectAsync(run, "ai", "data_freshness"))
            {
                return (Fail, missing);
            }

            try
            {
                return (await run.RowsAsync("SELECT TOP (1) dataset, as_of_date, source FROM ai.data_freshness;")).Count == 1
                    ? (Pass, "")
                    : (Fail, $"{missing}: no rows");
            }
            catch (SqlException ex) when (ex.Number is 207 or 208 or 229)
            {
                return (Fail, missing);
            }
        });

        await run.CheckAsync("requiredViewUserScope", async () =>
        {
            const string missing = "ai.user_scope missing or incomplete";
            if (!await CanSelectAsync(run, "ai", "user_scope") || await ColumnsAsync(run, "ai", "user_scope") is not { } columns)
            {
                return (Fail, missing);
            }

            var absent = UserScopeColumns.Except(columns, StringComparer.OrdinalIgnoreCase).ToList();
            return absent.Count == 0 ? (Pass, "") : (Fail, $"{missing}: no column {string.Join(", ", absent)}");
        });

        await run.CheckAsync("requiredViewsDynamicReports", async () =>
        {
            foreach (var view in DynamicReportViews)
            {
                if (!await CanSelectAsync(run, "ai", view) || await ColumnsAsync(run, "ai", view) is null)
                {
                    return (Warn, "dynamic report views missing"); // Fail from MVP on (E02 §5.5)
                }
            }

            return (Pass, "");
        });

        return run.Report(version, edition);
    }

    private async Task<(ConnectionCheckStatus Status, string Detail)> CheckCatalogueAsync(ConnectionTestRun run)
    {
        IReadOnlyList<ReferencedObject> objects;
        try
        {
            objects = catalogue.GetReferencedObjects();
        }
        catch (InvalidOperationException ex)
        {
            return (Fail, $"the catalogue cannot be read: {ex.Message}");
        }

        if (objects.Count == 0)
        {
            return (Warn, "catalogue not loaded");
        }

        var bad = new List<string>();
        foreach (var item in objects)
        {
            var usable = item.IsProcedure
                ? await HasPermissionAsync(run, item.Schema, item.Name, "EXECUTE")
                : await CanSelectAsync(run, item.Schema, item.Name) && await ColumnsAsync(run, item.Schema, item.Name) is not null;
            if (!usable)
            {
                bad.Add($"{item.Schema}.{item.Name}");
            }
        }

        return bad.Count == 0 ? (Pass, "") : (Fail, $"missing or not accessible: {string.Join(", ", bad)}");
    }

    private static Task<bool> CanSelectAsync(ConnectionTestRun run, string schema, string name) =>
        HasPermissionAsync(run, schema, name, "SELECT");

    // NULL, the answer for an object that does not exist, is no permission either.
    private static async Task<bool> HasPermissionAsync(ConnectionTestRun run, string schema, string name, string permission) =>
        await run.ScalarAsync($"SELECT HAS_PERMS_BY_NAME({Literal(Quote(schema, name))}, N'OBJECT', N'{permission}');") is 1;

    /// <summary>The columns of a view, or null when SQL Server cannot describe it.</summary>
    private static async Task<List<string>?> ColumnsAsync(ConnectionTestRun run, string schema, string name)
    {
        var rows = await run.RowsAsync(
            $"SELECT name, error_number FROM sys.dm_exec_describe_first_result_set({Literal($"SELECT TOP (0) * FROM {Quote(schema, name)}")}, NULL, 0);");
        return rows.Count == 0 || rows.Any(r => r[1] is not null) ? null : rows.Select(r => r[0] as string ?? "").ToList();
    }

    private static string Quote(string schema, string name) =>
        $"[{schema.Replace("]", "]]", StringComparison.Ordinal)}].[{name.Replace("]", "]]", StringComparison.Ordinal)}]";

    private static string Literal(string text) => $"N'{text.Replace("'", "''", StringComparison.Ordinal)}'";
}
