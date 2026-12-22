using System.Data.Common;

namespace Colorfly.Agent.Core.Tenancy;

/// <summary>An open connection to a tenant database and one of the tenant's connection slots. Disposing gives both back.</summary>
public sealed class TenantConnectionLease : IAsyncDisposable
{
    private readonly Func<Exception, TenantDbUnavailableException?> classify;
    private Action? release;

    /// <param name="connection">The open connection; the lease owns it.</param>
    /// <param name="classify">Reports a failed command to the breaker, see <see cref="ReportCommandFailure"/>.</param>
    /// <param name="release">Called once, after the connection is closed.</param>
    public TenantConnectionLease(DbConnection connection, Func<Exception, TenantDbUnavailableException?> classify, Action release)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(classify);
        ArgumentNullException.ThrowIfNull(release);
        Connection = connection;
        this.classify = classify;
        this.release = release;
    }

    public DbConnection Connection { get; }

    /// <summary>
    /// Call it when a command on this connection failed. When the connection itself broke (E02 §3.6 F11), the failure
    /// counts for the breaker and the result is the exception to throw instead; otherwise the result is null.
    /// </summary>
    public TenantDbUnavailableException? ReportCommandFailure(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return classify(exception);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref release, null) is not { } free)
        {
            return;
        }

        try
        {
            await Connection.DisposeAsync();
        }
        finally
        {
            free();
        }
    }
}
