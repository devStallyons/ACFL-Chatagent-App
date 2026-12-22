using Microsoft.Data.SqlClient;

namespace Colorfly.TestClient.Relay;

/// <summary>One active row of <c>TBL_USER_MAS</c> with the given email address.</summary>
internal sealed record DirectoryUser(string UserCode, string? Name, string? PortalRole, string? Password);

/// <summary>
/// Reads the sign-in columns of <c>dbo.TBL_USER_MAS</c> in a tenant database: on the local SQL Server as the login
/// <c>testclient_login</c> (docker/sqlserver/init/02d_testclient_login.sql), which may read nothing else; for a tenant with
/// its own sign-in database (a remote tenant, Development only) with the login of its tenants file entry.
/// </summary>
internal sealed class UserDirectory(RelaySettings settings)
{
    // AF = active and DF = deleted, as the fixtures use them (to be confirmed with the client).
    // TOP (2): one row is a match; two rows with the same address are refused by the caller.
    private const string FindByEmail = """
        SELECT TOP (2) USER_CODE, USER_NAME, USER_ROLE, PASSWORD
        FROM dbo.TBL_USER_MAS
        WHERE LTRIM(RTRIM(USER_EMAIL)) = @email
          AND AF = 1
          AND (DF IS NULL OR DF = 0)
        """;

    public bool Serves(RelayTenant tenant) => ConnectionStringFor(tenant) is not null;

    /// <exception cref="SqlException">The database cannot be reached or the login has no access.</exception>
    public async Task<IReadOnlyList<DirectoryUser>> FindByEmailAsync(RelayTenant tenant, string email, CancellationToken ct)
    {
        var connectionString = ConnectionStringFor(tenant) ?? throw new InvalidOperationException("No database for this tenant.");
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(ct);

        await using var command = new SqlCommand(FindByEmail, connection) { CommandTimeout = 10 };
        command.Parameters.Add(new SqlParameter("@email", System.Data.SqlDbType.NVarChar, 256) { Value = email });

        var users = new List<DirectoryUser>(2);
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            users.Add(new DirectoryUser(
                reader.GetString(0),
                reader.IsDBNull(1) ? null : reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3)));
        }

        return users;
    }

    private string? ConnectionStringFor(RelayTenant tenant)
    {
        if (tenant.SignIn is { } own && settings.Environment == RelaySettings.Development)
        {
            return own.ConnectionString;
        }

        if (settings.LoginConnectionString is null || !settings.LoginDatabases.TryGetValue(tenant.Key, out var database))
        {
            return null;
        }

        return new SqlConnectionStringBuilder(settings.LoginConnectionString)
        {
            InitialCatalog = database,
            ApplicationName = "colorfly-testclient-login",
            ConnectTimeout = 5,
        }.ConnectionString;
    }
}
