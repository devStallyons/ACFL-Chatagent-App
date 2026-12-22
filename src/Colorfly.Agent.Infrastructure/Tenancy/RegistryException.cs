namespace Colorfly.Agent.Infrastructure.Tenancy;

internal enum RegistryProblem
{
    /// <summary>Locked or not readable now; a later try can succeed.</summary>
    Unavailable,

    /// <summary>Somebody must act: wrong file permissions, a damaged file, missing keys.</summary>
    Refused,

    /// <summary>The change breaks a uniqueness rule of the registry.</summary>
    Duplicate,
}

/// <summary>The registry cannot be used. The message is safe to log and to show to the operator.</summary>
internal sealed class RegistryException(RegistryProblem problem, string message) : Exception(message)
{
    public RegistryProblem Problem { get; } = problem;
}
