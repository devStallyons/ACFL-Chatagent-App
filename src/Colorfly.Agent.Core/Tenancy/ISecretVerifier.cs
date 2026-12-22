namespace Colorfly.Agent.Core.Tenancy;

/// <summary>Which stored secret a presented secret matches.</summary>
public enum SecretCheckResult
{
    None,
    Current,
    Previous,
}

/// <summary>Checks the secret of a request (E02 §3.5 step 4).</summary>
public interface ISecretVerifier
{
    /// <summary>
    /// Does the same work for a missing entry, a malformed secret and a wrong secret. Call it on every request, also
    /// when the tenant is unknown (<paramref name="entry"/> null), so that the time tells the caller nothing. The
    /// status of the tenant is not part of the result.
    /// </summary>
    SecretCheckResult Verify(ReadOnlySpan<char> presentedSecret, TenantEntry? entry);
}
