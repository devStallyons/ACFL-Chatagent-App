using System.Globalization;
using Colorfly.Agent.Core.Tenancy;
using Microsoft.Data.SqlClient;

namespace Colorfly.Agent.Infrastructure.Tenancy;

/// <summary>
/// Builds the connection strings of E02 §7.4. The certificate of the server is checked unless the tenant's own setting
/// says otherwise (client decision of 2026-12-17); no text of the tenant can change that, as every value is set here.
/// </summary>
internal static class TenantConnectionString
{
    public static string ForPool(TenantDbTarget target, string password, TenantDbOptions options)
    {
        var builder = Create(target, password);
        builder.ConnectTimeout = options.ConnectTimeoutSeconds;
        builder.Pooling = true;
        builder.MinPoolSize = 0;
        builder.MaxPoolSize = options.MaxPoolSize;

        // After a failed login SqlClient would answer from a cached error for up to a minute, also after the database is
        // back. Our own breaker decides instead.
        builder.PoolBlockingPeriod = PoolBlockingPeriod.NeverBlock;
        return builder.ConnectionString;
    }

    /// <summary>For the connection test: not pooled, so it never leaves anything in the pool of the tenant.</summary>
    public static string ForTest(TenantDbTarget target, string password, TimeSpan connectTimeout)
    {
        var builder = Create(target, password);
        builder.ConnectTimeout = (int)connectTimeout.TotalSeconds;
        builder.Pooling = false;
        return builder.ConnectionString;
    }

    private static SqlConnectionStringBuilder Create(TenantDbTarget target, string password)
    {
        var builder = new SqlConnectionStringBuilder
        {
            DataSource = string.Create(CultureInfo.InvariantCulture, $"tcp:{target.Host},{target.Port}"),
            InitialCatalog = target.Database,
            UserID = target.Username,
            Password = password,
            Encrypt = target.Encrypt switch
            {
                SqlEncryptMode.Strict => SqlConnectionEncryptOption.Strict,
                SqlEncryptMode.Mandatory => SqlConnectionEncryptOption.Mandatory,
                _ => throw new InvalidOperationException("Unknown encrypt mode."),
            },
            TrustServerCertificate = target.TrustServerCertificate,
            ApplicationName = "colorfly-aiagent",
            CommandTimeout = 30,
            ConnectRetryCount = 1,
            ConnectRetryInterval = 2,
            MultipleActiveResultSets = false,
            ApplicationIntent = ApplicationIntent.ReadOnly,
            PersistSecurityInfo = false,
        };
        if (!string.IsNullOrEmpty(target.HostNameInCertificate))
        {
            builder.HostNameInCertificate = target.HostNameInCertificate;
        }

        return builder;
    }
}
