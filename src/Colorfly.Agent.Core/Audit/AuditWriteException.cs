namespace Colorfly.Agent.Core.Audit;

/// <summary>
/// The audit trail could not be written. Never has an inner exception: the text of a SQL error can name the server or
/// the login.
/// </summary>
public sealed class AuditWriteException(string message) : Exception(message);
