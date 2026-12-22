using System.Security.Authentication;
using Colorfly.Agent.Core.Tenancy;
using Microsoft.Data.SqlClient;

namespace Colorfly.Agent.Infrastructure.Tenancy;

/// <summary>Sorts errors of SqlClient into the failure states of E02 §3.6.</summary>
internal static class SqlFailure
{
    /// <summary>F8-F10: why a connection could not be opened.</summary>
    public static (TenantDbFailure Failure, int Number) OfOpen(Exception exception) => exception switch
    {
        SqlException { Number: 18456 or 18452 or 18470 or 18486 or 18487 or 18488 } ex => (TenantDbFailure.LoginFailed, ex.Number),
        SqlException { Number: 4060 or 4064 or 916 } ex => (TenantDbFailure.DbUnavailable, ex.Number),
        SqlException ex when IsTls(ex) => (TenantDbFailure.TlsFailed, ex.Number),
        SqlException ex => (TenantDbFailure.ConnectFailed, ex.Number),
        _ => (TenantDbFailure.ConnectFailed, 0),
    };

    /// <summary>
    /// F11: the connection broke while it was in use. Besides the listed numbers (Windows) this is every error of
    /// severity 20 or more, after which SQL Server or the network has ended the connection. A query timeout (-2) is not.
    /// </summary>
    public static bool IsBrokenTransport(Exception exception) =>
        exception is SqlException ex && (ex.Number is 10053 or 10054 or 233 or -1 || ex.Class >= 20);

    private static bool IsTls(SqlException exception)
    {
        // 20: the server refuses encryption. 0x8009xxxx: errors of the Windows TLS library.
        if (exception.Number == 20 || (uint)exception.Number >> 16 == 0x8009)
        {
            return true;
        }

        for (Exception? inner = exception.InnerException; inner is not null; inner = inner.InnerException)
        {
            if (inner is AuthenticationException)
            {
                return true;
            }
        }

        return false;
    }
}
