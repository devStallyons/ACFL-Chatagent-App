using Colorfly.Agent.Core.Runs;

namespace Colorfly.Agent.Core.Conversations;

/// <summary>
/// The thread or result does not exist for this caller: unknown, expired, deleted, or owned by another user or tenant.
/// Neither the client nor the model may learn which (BR-CONV-E04-02). Inside a tool it is the tool error
/// <c>NOT_FOUND</c>, in the REST API a 404.
/// </summary>
/// <param name="refType">One of <see cref="RefTypes"/>.</param>
public sealed class NotFoundException(string refType) : Exception($"The {refType} was not found.")
{
    public string RefType { get; } = refType;
}

/// <summary>Kinds of ids in the audit event <c>foreign_ref_attempt</c> (E04 §8.3).</summary>
public static class RefTypes
{
    public const string Thread = "thread";
    public const string Run = "run";
    public const string Result = "result";
    public const string File = "file";

    public const string Confirmation = "confirmation";
}

/// <summary>
/// Notes in the audit trail that a caller used an id of another user or tenant (FR-CONV-008). The stores do this
/// themselves; nobody who catches a <see cref="NotFoundException"/> has to.
/// </summary>
public interface IForeignReferenceLog
{
    /// <summary>Returns at once, so that the answer takes as long as for an unknown id. Only a hash of the id is kept.</summary>
    void ForeignReference(TenantUserContext caller, string refType, string id);
}
