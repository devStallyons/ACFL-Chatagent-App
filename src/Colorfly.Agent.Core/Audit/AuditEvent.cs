namespace Colorfly.Agent.Core.Audit;

/// <summary>Result of the audited action (E02 §8.3).</summary>
public enum AuditOutcome
{
    Succeeded,
    Failed,
    NoOp,
}

/// <summary>One row of <c>audit.audit_event</c> (E13 §6). The writer adds the id, the time and the instance.</summary>
/// <param name="Type">Event name, at most 40 characters, for example <c>tenant.created</c>.</param>
/// <param name="Actor">User id, admin name or <c>system</c>, at most 128 characters.</param>
/// <param name="Outcome">Result of the action.</param>
public sealed record AuditEvent(string Type, string Actor, AuditOutcome Outcome)
{
    /// <summary>Internal tenant id, when the event belongs to a tenant.</summary>
    public Guid? TenantId { get; init; }

    /// <summary>Run that caused the event, as sent by the client (at most 64 characters).</summary>
    public string? RunId { get; init; }

    /// <summary>For an event after the run: the run it goes back to.</summary>
    public string? OriginRunId { get; init; }

    /// <summary>
    /// Event-specific fields, stored as a JSON object with these names. Never a password, secret, hash, ciphertext or
    /// unmasked personal data (BR-AUD-E13-08).
    /// </summary>
    public IReadOnlyDictionary<string, object?> Payload { get; init; } = new Dictionary<string, object?>();
}
