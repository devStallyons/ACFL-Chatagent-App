using System.Buffers.Binary;
using System.Buffers.Text;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using Colorfly.Agent.Core.Exports;
using Colorfly.Agent.Infrastructure.Tenancy;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;

namespace Colorfly.Agent.Infrastructure.Delivery;

/// <summary>
/// The keys of E10: the encryption of contact addresses, their lookup hash, and the HMAC of the links <c>/f/</c> and
/// <c>/u/</c>. Keys that are not configured are derived from the current secret pepper, so a rotation of the pepper needs a
/// new hash of every contact.
/// </summary>
internal sealed class DeliveryKeys
{
    private const string ContactPurpose = "Colorfly.Contacts.v1";
    private const int MacBytes = 16;

    private readonly KeyRing keyRing;
    private readonly IDataProtector contacts;
    private readonly Lazy<byte[]> hashKey;
    private readonly Lazy<(byte Id, Dictionary<byte, byte[]> All)> linkKeys;

    public DeliveryKeys(IDataProtectionProvider provider, KeyRing keyRing, SecretHasher hasher, IOptions<DeliveryKeyOptions> options)
    {
        ArgumentNullException.ThrowIfNull(provider);
        this.keyRing = keyRing;
        contacts = provider.CreateProtector(ContactPurpose);
        hashKey = new(() => Derive(hasher, "colorfly.contacts.address_hash.v1"));
        linkKeys = new(() =>
        {
            var all = new Dictionary<byte, byte[]>();
            foreach (var (id, value) in options.Value.LinkKeys)
            {
                if (byte.TryParse(id, out var kid) && kid > 0 && Convert.FromBase64String(value) is { Length: >= 32 } key)
                {
                    all[kid] = key;
                }
            }

            if (all.Count == 0)
            {
                all[1] = Derive(hasher, "colorfly.delivery.links.v1");
            }

            return (all.Keys.Max(), all);
        });
    }

    public byte[] Protect(string address)
    {
        keyRing.EnsureUsable();
        return contacts.Protect(Encoding.UTF8.GetBytes(address));
    }

    public string Unprotect(byte[] encrypted)
    {
        keyRing.EnsureUsable();
        return Encoding.UTF8.GetString(contacts.Unprotect(encrypted));
    }

    /// <summary>HMAC-SHA256 of the normal form (BR-DLV-E10-09): the same number finds the same contacts in every tenant.</summary>
    public byte[] HashOf(string normalizedAddress) => HMACSHA256.HashData(hashKey.Value, Encoding.UTF8.GetBytes(normalizedAddress));

    /// <summary>A token of a payload: version 1, key id, payload, the first 16 bytes of the HMAC; base64url.</summary>
    public string Sign(ReadOnlySpan<byte> payload)
    {
        var (id, all) = linkKeys.Value;
        var token = new byte[2 + payload.Length + MacBytes];
        token[0] = 1;
        token[1] = id;
        payload.CopyTo(token.AsSpan(2));
        HMACSHA256.HashData(all[id], token.AsSpan(0, 2 + payload.Length)).AsSpan(0, MacBytes).CopyTo(token.AsSpan(2 + payload.Length));
        return Base64Url.EncodeToString(token);
    }

    /// <summary>The payload of a valid token; null for anything else.</summary>
    public byte[]? Verify(string? token)
    {
        if (token is null or { Length: > 200 } || !Base64Url.IsValid(token))
        {
            return null;
        }

        var bytes = Base64Url.DecodeFromChars(token);
        if (bytes.Length <= 2 + MacBytes || bytes[0] != 1 || !linkKeys.Value.All.TryGetValue(bytes[1], out var key))
        {
            return null;
        }

        var mac = HMACSHA256.HashData(key, bytes.AsSpan(0, bytes.Length - MacBytes)).AsSpan(0, MacBytes);
        return CryptographicOperations.FixedTimeEquals(mac, bytes.AsSpan(bytes.Length - MacBytes)) ? bytes[2..^MacBytes] : null;
    }

    /// <summary>
    /// A link to a file (BR-EXP-E09-32): <c>base64url(payload) + "." + base64url(HMAC-SHA256(key[kid], payload))</c>, where
    /// the payload is version 1, the key id and <paramref name="body"/>.
    /// </summary>
    public string SignWithFullMac(ReadOnlySpan<byte> body)
    {
        var (id, all) = linkKeys.Value;
        var payload = new byte[2 + body.Length];
        payload[0] = 1;
        payload[1] = id;
        body.CopyTo(payload.AsSpan(2));
        return Base64Url.EncodeToString(payload) + "." + Base64Url.EncodeToString(HMACSHA256.HashData(all[id], payload));
    }

    /// <summary>The body of a valid token of <see cref="SignWithFullMac"/> of <paramref name="bodyLength"/> bytes; null for anything else.</summary>
    public byte[]? VerifyFullMac(string? token, int bodyLength)
    {
        var payloadChars = Base64Url.GetEncodedLength(2 + bodyLength);
        var macChars = Base64Url.GetEncodedLength(HMACSHA256.HashSizeInBytes);
        if (token is null || token.Length != payloadChars + 1 + macChars || token[payloadChars] != '.'
            || !Base64Url.IsValid(token.AsSpan(0, payloadChars)) || !Base64Url.IsValid(token.AsSpan(payloadChars + 1)))
        {
            return null;
        }

        var payload = Base64Url.DecodeFromChars(token.AsSpan(0, payloadChars));
        var mac = Base64Url.DecodeFromChars(token.AsSpan(payloadChars + 1));
        if (payload.Length != 2 + bodyLength || mac.Length != HMACSHA256.HashSizeInBytes || payload[0] != 1 || !linkKeys.Value.All.TryGetValue(payload[1], out var key))
        {
            return null;
        }

        return CryptographicOperations.FixedTimeEquals(HMACSHA256.HashData(key, payload), mac) ? payload[2..] : null;
    }

    private static byte[] Derive(SecretHasher hasher, string label) =>
        hasher.TryGetPepper(hasher.CurrentVersion, out var pepper)
            ? HKDF.DeriveKey(HashAlgorithmName.SHA256, pepper, 32, info: Encoding.ASCII.GetBytes(label))
            : throw new InvalidOperationException("The secret pepper is not set, so delivery keys cannot be derived.");
}

/// <summary>Where a link to a file goes (BR-EXP-E09-32): the last byte of its payload.</summary>
internal enum LinkPurpose : byte
{
    Email = 1,
    WhatsApp = 2,
}

/// <summary>Links without a login: the download of a file (<c>/f/</c>) and the unsubscribe of a schedule (<c>/u/</c>).</summary>
internal sealed class SignedLinks(DeliveryKeys keys)
{
    private const byte UnsubscribePurpose = 2;

    /// <summary>File id (16 bytes), <c>exp</c> in Unix seconds (8 bytes) and the purpose (1 byte): 25, and 27 with version and kid.</summary>
    private const int FileBody = 16 + 8 + 1;

    /// <summary>The longest life of a link to a file (BR-EXP-E09-34).</summary>
    private static readonly TimeSpan MaxFileLinkLife = TimeSpan.FromDays(7);

    /// <summary>
    /// The link of a delivery to a file: it ends with the file, and at most 7 days after now (BR-EXP-E09-34). A file with
    /// personal data never gets one (BR-EXP-E09-35, [DR-0084]); it goes only as an attachment or in the chat.
    /// </summary>
    /// <exception cref="InvalidOperationException">The file has personal data.</exception>
    public string ForFile(FileRow file, DateTimeOffset now, LinkPurpose purpose = LinkPurpose.Email)
    {
        ArgumentNullException.ThrowIfNull(file);
        if (file.ContainsPii)
        {
            throw new InvalidOperationException("A file with personal data never gets a signed link.");
        }

        var latest = now + MaxFileLinkLife;
        return ForFile(file.Id, file.ExpiresAt < latest ? file.ExpiresAt : latest, purpose);
    }

    /// <summary>
    /// The token of BR-EXP-E09-32, 80 characters: version, key id, the 16 bytes of the file id, the end and the purpose,
    /// and the HMAC-SHA256 of them. No tenant: the link names a file and nothing else. The link stops working with the file anyway.
    /// </summary>
    /// <exception cref="InvalidOperationException">An id of before the 16-byte form, which no link can carry.</exception>
    public string ForFile(string fileId, DateTimeOffset expiresAt, LinkPurpose purpose = LinkPurpose.Email)
    {
        ArgumentNullException.ThrowIfNull(fileId);
        Span<byte> body = stackalloc byte[FileBody];
        if (!FileIds.TryToBytes(fileId, body))
        {
            throw new InvalidOperationException("The id of this file does not fit into a signed link.");
        }

        BinaryPrimitives.WriteInt64BigEndian(body[16..], expiresAt.ToUnixTimeSeconds());
        body[24] = (byte)purpose;
        return keys.SignWithFullMac(body);
    }

    /// <summary>The file of a valid, unexpired token.</summary>
    public string? FileOf(string? token, DateTimeOffset now) => TryValidate(token, now, out var fileId, out _) ? fileId : null;

    /// <summary>Checks the signature in constant time, then the end.</summary>
    public bool TryValidate(string? token, DateTimeOffset now, [NotNullWhen(true)] out string? fileId, out LinkPurpose purpose)
    {
        (fileId, purpose) = (null, default);
        if (keys.VerifyFullMac(token, FileBody) is not { } body
            || BinaryPrimitives.ReadInt64BigEndian(body.AsSpan(16)) <= now.ToUnixTimeSeconds()
            || body[24] is not ((byte)LinkPurpose.Email or (byte)LinkPurpose.WhatsApp))
        {
            return false;
        }

        (fileId, purpose) = (FileIds.FromBytes(body.AsSpan(0, 16)), (LinkPurpose)body[24]);
        return true;
    }

    /// <summary>No end: it works while the schedule exists (UC-DLV-05).</summary>
    public string ForUnsubscribe(Guid tenantId, Guid scheduleId, Guid contactId)
    {
        var payload = new byte[1 + 48];
        payload[0] = UnsubscribePurpose;
        tenantId.TryWriteBytes(payload.AsSpan(1), bigEndian: true, out _);
        scheduleId.TryWriteBytes(payload.AsSpan(17), bigEndian: true, out _);
        contactId.TryWriteBytes(payload.AsSpan(33), bigEndian: true, out _);
        return keys.Sign(payload);
    }

    public (Guid TenantId, Guid ScheduleId, Guid ContactId)? UnsubscribeOf(string? token) =>
        keys.Verify(token) is { Length: 49 } payload && payload[0] == UnsubscribePurpose
            ? (new Guid(payload.AsSpan(1, 16), bigEndian: true), new Guid(payload.AsSpan(17, 16), bigEndian: true), new Guid(payload.AsSpan(33, 16), bigEndian: true))
            : null;
}
