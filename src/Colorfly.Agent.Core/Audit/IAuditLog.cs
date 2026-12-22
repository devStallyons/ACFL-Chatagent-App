namespace Colorfly.Agent.Core.Audit;

/// <summary>The append-only audit trail in the agent database (E13 §5.1).</summary>
public interface IAuditLog
{
    /// <summary>Writes one event and returns its audit id.</summary>
    /// <exception cref="AuditWriteException">The event is not stored, or it is unknown whether it is.</exception>
    Task<string> WriteEventAsync(AuditEvent auditEvent, CancellationToken ct);

    /// <summary>
    /// Writes the record of a run that has ended and returns its audit id. There is one per run: for a run that has one
    /// already, its id is returned.
    /// </summary>
    /// <exception cref="AuditWriteException">The record is not stored, or it is unknown whether it is.</exception>
    Task<string> WriteRunAsync(AuditRunRecord run, CancellationToken ct);
}
