// SPDX-License-Identifier: Apache-2.0
using System.Buffers.Binary;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace Starling.Net.WebRtc;

internal enum StunClass
{
    Unknown = 0,
    Request = 1,
    SuccessResponse = 2,
    ErrorResponse = 3,
    Indication = 4,
}

/// <summary>The STUN methods of ICE (RFC 8445) and TURN (RFC 8656).</summary>
internal enum StunMethod : ushort
{
    Unknown = 0,
    Binding = 0x001,
    Allocate = 0x003,
    Refresh = 0x004,
    Send = 0x006,
    Data = 0x007,
    CreatePermission = 0x008,
}

/// <summary>A STUN message (RFC 8489) with the attributes ICE (RFC 8445) and TURN (RFC 8656) use.</summary>
internal sealed class StunMessage
{
    public const uint MagicCookie = 0x2112A442;
    private const int HeaderLength = 20;
    private const ushort Username = 0x0006;
    private const ushort MessageIntegrity = 0x0008;
    private const ushort ErrorCodeAttribute = 0x0009;
    private const ushort XorMappedAddress = 0x0020;
    private const ushort LifetimeAttribute = 0x000D;
    private const ushort XorPeerAddress = 0x0012;
    private const ushort DataAttribute = 0x0013;
    private const ushort RealmAttribute = 0x0014;
    private const ushort NonceAttribute = 0x0015;
    private const ushort XorRelayedAddress = 0x0016;
    private const ushort RequestedTransportAttribute = 0x0019;
    private const byte UdpProtocol = 17;
    private const ushort MappedAddress = 0x0001;
    private const ushort PriorityAttribute = 0x0024;
    private const ushort UseCandidateAttribute = 0x0025;
    private const ushort Fingerprint = 0x8028;
    private const ushort IceControlledAttribute = 0x8029;
    private const ushort IceControllingAttribute = 0x802A;
    private const uint FingerprintXor = 0x5354554E;

    public required StunClass Class { get; init; }

    public StunMethod Method { get; init; } = StunMethod.Binding;

    public required byte[] TransactionId { get; init; }

    public string? UserName { get; init; }

    public uint? Priority { get; init; }

    public bool UseCandidate { get; init; }

    public ulong? IceControlling { get; init; }

    public ulong? IceControlled { get; init; }

    public IPEndPoint? MappedEndPoint { get; init; }

    public int? ErrorCode { get; init; }

    public string? Realm { get; init; }

    public string? Nonce { get; init; }

    /// <summary>The LIFETIME attribute, in seconds.</summary>
    public uint? Lifetime { get; init; }

    /// <summary>Adds REQUESTED-TRANSPORT for UDP to an Allocate request.</summary>
    public bool RequestUdp { get; init; }

    public IPEndPoint? RelayedEndPoint { get; init; }

    public IPEndPoint? PeerEndPoint { get; init; }

    public byte[]? Data { get; init; }

    /// <summary>The MESSAGE-INTEGRITY value and the bytes it covers, kept for <see cref="HasValidIntegrity"/>.</summary>
    private byte[]? _integrity;
    private byte[]? _integrityInput;

    public static byte[] NewTransactionId() => RandomNumberGenerator.GetBytes(12);

    /// <summary>Whether the first byte marks a STUN message on a multiplexed socket (RFC 7983).</summary>
    public static bool IsStun(ReadOnlySpan<byte> packet) =>
        packet.Length >= HeaderLength && packet[0] < 4 && BinaryPrimitives.ReadUInt32BigEndian(packet[4..]) == MagicCookie;

    /// <summary>The MESSAGE-INTEGRITY key of a short-term credential, such as an ICE password.</summary>
    public static byte[] ShortTermKey(string password) => Encoding.UTF8.GetBytes(password);

    /// <summary>The MESSAGE-INTEGRITY key of a long-term credential (RFC 8489 §9.2.2), without SASLprep.</summary>
    public static byte[] LongTermKey(string userName, string realm, string password) =>
        MD5.HashData(Encoding.UTF8.GetBytes(userName + ":" + realm + ":" + password));

    public bool HasValidIntegrity(byte[] key)
    {
        if (_integrity is null || _integrityInput is null)
        {
            return false;
        }

        var expected = HMACSHA1.HashData(key, _integrityInput);
        return CryptographicOperations.FixedTimeEquals(expected, _integrity);
    }

    public bool HasIntegrity => _integrity is not null;

    /// <summary>Serializes the message. A non-null <paramref name="integrityKey"/> adds MESSAGE-INTEGRITY. FINGERPRINT always ends it.</summary>
    public byte[] Encode(byte[]? integrityKey)
    {
        var body = new List<byte>(128);
        if (UserName is not null)
        {
            AddAttribute(body, Username, Encoding.UTF8.GetBytes(UserName));
        }

        if (Realm is not null)
        {
            AddAttribute(body, RealmAttribute, Encoding.UTF8.GetBytes(Realm));
        }

        if (Nonce is not null)
        {
            AddAttribute(body, NonceAttribute, Encoding.UTF8.GetBytes(Nonce));
        }

        if (RequestUdp)
        {
            AddAttribute(body, RequestedTransportAttribute, [UdpProtocol, 0, 0, 0]);
        }

        if (Lifetime is { } lifetime)
        {
            var value = new byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(value, lifetime);
            AddAttribute(body, LifetimeAttribute, value);
        }

        if (PeerEndPoint is not null)
        {
            AddAttribute(body, XorPeerAddress, EncodeXorAddress(PeerEndPoint, TransactionId));
        }

        if (Data is not null)
        {
            AddAttribute(body, DataAttribute, Data);
        }

        if (MappedEndPoint is not null)
        {
            AddAttribute(body, XorMappedAddress, EncodeXorAddress(MappedEndPoint, TransactionId));
        }

        if (ErrorCode is { } code)
        {
            var value = new byte[4];
            value[2] = (byte)(code / 100);
            value[3] = (byte)(code % 100);
            AddAttribute(body, ErrorCodeAttribute, value);
        }

        if (Priority is { } priority)
        {
            var value = new byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(value, priority);
            AddAttribute(body, PriorityAttribute, value);
        }

        if (UseCandidate)
        {
            AddAttribute(body, UseCandidateAttribute, []);
        }

        if (IceControlling is { } controlling)
        {
            var value = new byte[8];
            BinaryPrimitives.WriteUInt64BigEndian(value, controlling);
            AddAttribute(body, IceControllingAttribute, value);
        }

        if (IceControlled is { } controlled)
        {
            var value = new byte[8];
            BinaryPrimitives.WriteUInt64BigEndian(value, controlled);
            AddAttribute(body, IceControlledAttribute, value);
        }

        if (integrityKey is not null)
        {
            // The length field covers MESSAGE-INTEGRITY when the HMAC is computed.
            var covered = WithHeader(body, body.Count + 24);
            var hmac = HMACSHA1.HashData(integrityKey, covered);
            AddAttribute(body, MessageIntegrity, hmac);
        }

        var beforeFingerprint = WithHeader(body, body.Count + 8);
        var crc = Crc32.Compute(beforeFingerprint) ^ FingerprintXor;
        var fingerprint = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(fingerprint, crc);
        AddAttribute(body, Fingerprint, fingerprint);
        return WithHeader(body, body.Count);
    }

    private byte[] WithHeader(List<byte> body, int length)
    {
        var message = new byte[HeaderLength + body.Count];
        // Every method here is below 0x10, so its bits do not interleave with the class bits.
        var type = (ushort)((ushort)Method | Class switch
        {
            StunClass.Request => 0x0000,
            StunClass.SuccessResponse => 0x0100,
            StunClass.ErrorResponse => 0x0110,
            StunClass.Indication => 0x0010,
            _ => throw new InvalidOperationException("A STUN message needs a class."),
        });
        BinaryPrimitives.WriteUInt16BigEndian(message, type);
        BinaryPrimitives.WriteUInt16BigEndian(message.AsSpan(2), (ushort)length);
        BinaryPrimitives.WriteUInt32BigEndian(message.AsSpan(4), MagicCookie);
        TransactionId.CopyTo(message, 8);
        body.CopyTo(message, HeaderLength);
        return message;
    }

    private static void AddAttribute(List<byte> body, ushort type, ReadOnlySpan<byte> value)
    {
        Span<byte> header = stackalloc byte[4];
        BinaryPrimitives.WriteUInt16BigEndian(header, type);
        BinaryPrimitives.WriteUInt16BigEndian(header[2..], (ushort)value.Length);
        body.AddRange(header);
        body.AddRange(value);
        for (var pad = value.Length; pad % 4 != 0; pad++)
        {
            body.Add(0);
        }
    }

    private static byte[] EncodeXorAddress(IPEndPoint endPoint, byte[] transactionId)
    {
        var address = endPoint.Address.GetAddressBytes();
        var value = new byte[4 + address.Length];
        value[1] = address.Length == 4 ? (byte)1 : (byte)2;
        BinaryPrimitives.WriteUInt16BigEndian(value.AsSpan(2), (ushort)(endPoint.Port ^ (MagicCookie >> 16)));
        XorAddress(address, transactionId);
        address.CopyTo(value, 4);
        return value;
    }

    private static void XorAddress(Span<byte> address, byte[] transactionId)
    {
        Span<byte> key = stackalloc byte[16];
        BinaryPrimitives.WriteUInt32BigEndian(key, MagicCookie);
        transactionId.CopyTo(key[4..]);
        for (var i = 0; i < address.Length; i++)
        {
            address[i] ^= key[i];
        }
    }

    /// <summary>Parses a datagram. Returns null for anything that is not a well-formed STUN
    /// message of a <see cref="StunMethod"/> with a correct FINGERPRINT, if it has one.</summary>
    public static StunMessage? Parse(ReadOnlySpan<byte> packet)
    {
        if (!IsStun(packet))
        {
            return null;
        }

        var type = BinaryPrimitives.ReadUInt16BigEndian(packet);
        var length = BinaryPrimitives.ReadUInt16BigEndian(packet[2..]);
        var method = (StunMethod)(type & 0x3EEF);
        if (length % 4 != 0 || HeaderLength + length > packet.Length
            || method is not (StunMethod.Binding or StunMethod.Allocate or StunMethod.Refresh or StunMethod.Send or StunMethod.Data or StunMethod.CreatePermission))
        {
            return null;
        }

        var stunClass = (type & 0x0110) switch
        {
            0x0000 => StunClass.Request,
            0x0100 => StunClass.SuccessResponse,
            0x0110 => StunClass.ErrorResponse,
            _ => StunClass.Indication,
        };
        var transactionId = packet.Slice(8, 12).ToArray();
        string? userName = null;
        uint? priority = null;
        var useCandidate = false;
        ulong? controlling = null;
        ulong? controlled = null;
        IPEndPoint? mapped = null;
        int? errorCode = null;
        string? realm = null;
        string? nonce = null;
        uint? lifetime = null;
        IPEndPoint? relayed = null;
        IPEndPoint? peer = null;
        byte[]? data = null;
        byte[]? integrity = null;
        byte[]? integrityInput = null;
        var offset = HeaderLength;
        var end = HeaderLength + length;
        while (offset + 4 <= end)
        {
            var attributeType = BinaryPrimitives.ReadUInt16BigEndian(packet[offset..]);
            var attributeLength = BinaryPrimitives.ReadUInt16BigEndian(packet[(offset + 2)..]);
            var valueStart = offset + 4;
            if (valueStart + attributeLength > end)
            {
                return null;
            }

            var value = packet.Slice(valueStart, attributeLength);
            switch (attributeType)
            {
                case Username:
                    userName = Encoding.UTF8.GetString(value);
                    break;
                case PriorityAttribute when attributeLength == 4:
                    priority = BinaryPrimitives.ReadUInt32BigEndian(value);
                    break;
                case UseCandidateAttribute:
                    useCandidate = true;
                    break;
                case IceControllingAttribute when attributeLength == 8:
                    controlling = BinaryPrimitives.ReadUInt64BigEndian(value);
                    break;
                case IceControlledAttribute when attributeLength == 8:
                    controlled = BinaryPrimitives.ReadUInt64BigEndian(value);
                    break;
                case XorMappedAddress:
                    mapped = DecodeAddress(value, transactionId, xor: true) ?? mapped;
                    break;
                case MappedAddress when mapped is null:
                    mapped = DecodeAddress(value, transactionId, xor: false);
                    break;
                case RealmAttribute:
                    realm = Encoding.UTF8.GetString(value);
                    break;
                case NonceAttribute:
                    nonce = Encoding.UTF8.GetString(value);
                    break;
                case LifetimeAttribute when attributeLength == 4:
                    lifetime = BinaryPrimitives.ReadUInt32BigEndian(value);
                    break;
                case XorRelayedAddress:
                    relayed = DecodeAddress(value, transactionId, xor: true);
                    break;
                case XorPeerAddress:
                    peer = DecodeAddress(value, transactionId, xor: true);
                    break;
                case DataAttribute:
                    data = value.ToArray();
                    break;
                case ErrorCodeAttribute when attributeLength >= 4:
                    errorCode = (value[2] & 0x7) * 100 + value[3];
                    break;
                case MessageIntegrity when attributeLength == 20 && integrity is null:
                    integrity = value.ToArray();
                    integrityInput = packet[..offset].ToArray();
                    BinaryPrimitives.WriteUInt16BigEndian(integrityInput.AsSpan(2), (ushort)(offset + 24 - HeaderLength));
                    break;
                case Fingerprint when attributeLength == 4:
                    var covered = packet[..offset].ToArray();
                    BinaryPrimitives.WriteUInt16BigEndian(covered.AsSpan(2), (ushort)(offset + 8 - HeaderLength));
                    if ((Crc32.Compute(covered) ^ FingerprintXor) != BinaryPrimitives.ReadUInt32BigEndian(value))
                    {
                        return null;
                    }

                    break;
            }

            offset = valueStart + ((attributeLength + 3) & ~3);
        }

        return new StunMessage
        {
            Class = stunClass,
            Method = method,
            TransactionId = transactionId,
            UserName = userName,
            Priority = priority,
            UseCandidate = useCandidate,
            IceControlling = controlling,
            IceControlled = controlled,
            MappedEndPoint = mapped,
            ErrorCode = errorCode,
            Realm = realm,
            Nonce = nonce,
            Lifetime = lifetime,
            RelayedEndPoint = relayed,
            PeerEndPoint = peer,
            Data = data,
            _integrity = integrity,
            _integrityInput = integrityInput,
        };
    }

    private static IPEndPoint? DecodeAddress(ReadOnlySpan<byte> value, byte[] transactionId, bool xor)
    {
        if (value.Length < 8)
        {
            return null;
        }

        var family = value[1];
        var addressLength = family == 1 ? 4 : family == 2 ? 16 : 0;
        if (addressLength == 0 || value.Length < 4 + addressLength)
        {
            return null;
        }

        var port = BinaryPrimitives.ReadUInt16BigEndian(value[2..]);
        var address = value.Slice(4, addressLength).ToArray();
        if (xor)
        {
            port ^= (ushort)(MagicCookie >> 16);
            XorAddress(address, transactionId);
        }

        return new IPEndPoint(new IPAddress(address), port);
    }
}

/// <summary>CRC-32 (ISO 3309), which the STUN FINGERPRINT attribute uses.</summary>
internal static class Crc32
{
    private static readonly uint[] Table = BuildTable();

    private static uint[] BuildTable()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            var c = i;
            for (var k = 0; k < 8; k++)
            {
                c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
            }

            table[i] = c;
        }

        return table;
    }

    public static uint Compute(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in data)
        {
            crc = Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
        }

        return crc ^ 0xFFFFFFFFu;
    }
}
