namespace Colorfly.Agent.Core.Tenancy;

/// <summary>Kinds of failure of <see cref="ITenantAdmin"/>; <see cref="TenantAdminException.Code"/> gives the codes of E02 §5.1.</summary>
public enum TenantAdminError
{
    ValidationFailed,
    NotFound,
    Conflict,
    PreconditionFailed,
    TestFailed,
    RegistryUnavailable,
    AuditUnavailable,
}

/// <param name="Field">Field name as in the admin API, for example <c>port</c>.</param>
/// <param name="Message">What is wrong, without the value.</param>
public sealed record FieldError(string Field, string Message);

/// <summary>A refused or failed administration call. Nothing was changed. The message is safe to show to the operator.</summary>
public sealed class TenantAdminException(TenantAdminError error, string message) : Exception(message)
{
    public TenantAdminError Error { get; } = error;

    public string Code => Error switch
    {
        TenantAdminError.ValidationFailed => "VALIDATION_FAILED",
        TenantAdminError.NotFound => "NOT_FOUND",
        TenantAdminError.Conflict => "CONFLICT",
        TenantAdminError.PreconditionFailed => "PRECONDITION_FAILED",
        TenantAdminError.TestFailed => "TEST_FAILED",
        TenantAdminError.RegistryUnavailable => "REGISTRY_UNAVAILABLE",
        TenantAdminError.AuditUnavailable => "AUDIT_UNAVAILABLE",
        _ => throw new InvalidOperationException($"No code for {Error}."),
    };

    /// <summary>One entry per wrong field, for <see cref="TenantAdminError.ValidationFailed"/>.</summary>
    public IReadOnlyList<FieldError> Fields { get; init; } = [];

    /// <summary>The report, for <see cref="TenantAdminError.TestFailed"/>.</summary>
    public ConnectionTestReport? Test { get; init; }
}
