using System.Buffers.Binary;
using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using Colorfly.Agent.Core.Conversations;
using Colorfly.Agent.Core.Runs;
using Microsoft.AspNetCore.DataProtection;

namespace Colorfly.Agent.Api.Chat;

/// <summary>
/// The opaque <c>cursor</c> of the paged lists (BR-API-E03-22): the sort key of the last item, encrypted and signed by
/// Data Protection, base64url. The purpose names the route, the tenant and the user, so that a changed cursor, or one of
/// another user, thread or list, is refused like a made-up one (DR-0171). Cursors do not end; the key ring keeps old keys.
/// </summary>
internal sealed class PageCursors(IDataProtectionProvider provider)
{
    private const string Purpose = "Colorfly.Api.PageCursor.v1";

    /// <summary>Far more than a cursor of this class: anything longer is not looked at.</summary>
    private const int MaxLength = 512;

    public string OfThreads(TenantUserContext caller, ThreadPosition last)
    {
        var id = Encoding.UTF8.GetBytes(last.ThreadId);
        var key = new byte[8 + id.Length];
        BinaryPrimitives.WriteInt64BigEndian(key, last.LastActivityAt.UtcTicks);
        id.CopyTo(key, 8);
        return Write(caller, "threads", key);
    }

    /// <returns>Null for a cursor that this caller was not given for the list of threads.</returns>
    public ThreadPosition? ThreadsAfter(TenantUserContext caller, string cursor) =>
        Read(caller, "threads", cursor) is { Length: > 8 } key
            ? new(new DateTimeOffset(BinaryPrimitives.ReadInt64BigEndian(key), TimeSpan.Zero), Encoding.UTF8.GetString(key, 8, key.Length - 8))
            : null;

    public string OfMessages(TenantUserContext caller, string threadId, int seq)
    {
        var key = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(key, seq);
        return Write(caller, "messages/" + threadId, key);
    }

    /// <returns>Null for a cursor that this caller was not given for the messages of this thread.</returns>
    public int? MessagesBefore(TenantUserContext caller, string threadId, string cursor) =>
        Read(caller, "messages/" + threadId, cursor) is { Length: 4 } key ? BinaryPrimitives.ReadInt32BigEndian(key) : null;

    private string Write(TenantUserContext caller, string route, byte[] key) => Base64Url.EncodeToString(ProtectorOf(caller, route).Protect(key));

    private byte[]? Read(TenantUserContext caller, string route, string cursor)
    {
        if (cursor.Length > MaxLength || !Base64Url.IsValid(cursor))
        {
            return null;
        }

        try
        {
            return ProtectorOf(caller, route).Unprotect(Base64Url.DecodeFromChars(cursor));
        }
        catch (CryptographicException)
        {
            return null; // changed, foreign, or made with a key that is gone
        }
    }

    private IDataProtector ProtectorOf(TenantUserContext caller, string route) =>
        provider.CreateProtector(Purpose, route, caller.TenantId.ToString("D"), caller.UserId);
}
