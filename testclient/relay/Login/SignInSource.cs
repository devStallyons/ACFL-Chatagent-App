using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;

namespace Colorfly.TestClient.Relay;

/// <summary>
/// The database whose <c>TBL_USER_MAS</c> the users of one tenant sign in against, when it is not on the local SQL Server
/// of <c>TestClient:Login</c>: a remote tenant. From the tenants file, Development only. A class, so that nothing prints
/// the password.
/// </summary>
internal sealed partial class SignInSource
{
    private SignInSource(string connectionString) => ConnectionString = connectionString;

    /// <summary>Built from the fields only; no field can add a setting.</summary>
    public string ConnectionString { get; }

    /// <param name="trust">Encrypted, but the server certificate is not checked; with <c>Mandatory</c> only.</param>
    /// <param name="problem">What is wrong, without any value; null when the source is returned.</param>
    public static SignInSource? Create(
        string? host, int port, string? database, string? username, string? password, string? encrypt, bool trust, out string? problem)
    {
        problem = (host, database, username, password, encrypt) switch
        {
            _ when host is null || !HostPattern().IsMatch(host) => "host must be a host name or IP address",
            _ when port is < 1 or > 65535 => "port must be from 1 to 65535",
            _ when database is null || !DatabasePattern().IsMatch(database) => "database must be a database name",
            _ when username is not { Length: >= 1 and <= 128 } => "username must have 1 to 128 characters",
            _ when password is not { Length: >= 1 and <= 128 } => "password must have 1 to 128 characters",
            _ when encrypt is not ("Strict" or "Mandatory") => "encrypt must be Strict or Mandatory",
            _ when trust && encrypt != "Mandatory" => "trustServerCertificate needs encrypt Mandatory",
            _ => null,
        };
        if (problem is not null)
        {
            return null;
        }

        return new(new SqlConnectionStringBuilder
        {
            DataSource = string.Create(CultureInfo.InvariantCulture, $"tcp:{host},{port}"),
            InitialCatalog = database,
            UserID = username,
            Password = password,
            Encrypt = encrypt == "Strict" ? SqlConnectionEncryptOption.Strict : SqlConnectionEncryptOption.Mandatory,
            TrustServerCertificate = trust,
            ApplicationIntent = ApplicationIntent.ReadOnly,
            ApplicationName = "colorfly-testclient-login",
            ConnectTimeout = 10,
            PersistSecurityInfo = false,
        }.ConnectionString);
    }

    [GeneratedRegex(@"\A[A-Za-z0-9.\-]{1,253}\z")]
    private static partial Regex HostPattern();

    [GeneratedRegex(@"\A[A-Za-z0-9_]{1,128}\z")]
    private static partial Regex DatabasePattern();
}
