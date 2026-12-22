using System.Security.Cryptography;
using Colorfly.Agent.Infrastructure.Tenancy;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Colorfly.Agent.Infrastructure.Health;

/// <summary>Readiness check: the key ring can encrypt and decrypt, within 1 s (E01 §5.1).</summary>
public sealed class KeyRingHealthCheck(IServiceProvider services) : IHealthCheck
{
    public const string Name = "keyRing";

    private static readonly byte[] Probe = [1, 2, 3, 4];

    public static TimeSpan Timeout { get; } = TimeSpan.FromSeconds(1);

    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        try
        {
            return await Task.Run(RoundTrip, CancellationToken.None).WaitAsync(Timeout, cancellationToken)
                ? HealthCheckResult.Healthy()
                : new(context.Registration.FailureStatus, "The key ring gives back another value.");
        }
        catch (TimeoutException)
        {
            return new(context.Registration.FailureStatus, "No answer within 1 s.");
        }
        catch (RegistryException ex)
        {
            return new(context.Registration.FailureStatus, ex.Message);
        }
        catch (CryptographicException)
        {
            return new(context.Registration.FailureStatus, "The key ring is not readable.");
        }
    }

    private bool RoundTrip()
    {
        services.GetRequiredService<KeyRing>().Check();
        var protector = services.GetRequiredService<IDataProtectionProvider>().CreateProtector("Colorfly.Health.Probe");
        return protector.Unprotect(protector.Protect(Probe)).AsSpan().SequenceEqual(Probe);
    }
}
