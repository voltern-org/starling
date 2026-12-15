// SPDX-License-Identifier: Apache-2.0
using System.Buffers.Binary;
using System.Buffers.Text;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Starling.Js.Hosting;

/// <summary>WebAuthn §5.8.1 client data.</summary>
public static class WebAuthnClientData
{
    /// <summary>§5.8.1.1 serialization of a <c>CollectedClientData</c> with no
    /// members beyond the five that the algorithm names.</summary>
    /// <param name="type"><c>"webauthn.create"</c> or <c>"webauthn.get"</c>.</param>
    /// <param name="challenge">The challenge bytes, which the result holds base64url encoded.</param>
    /// <param name="origin">The serialized caller origin.</param>
    /// <param name="topOrigin">The serialized top-level origin for a caller that is
    /// not same origin with its ancestors, else null. Non-null sets <c>crossOrigin</c>.</param>
    public static byte[] Serialize(string type, ReadOnlySpan<byte> challenge, string origin, string? topOrigin)
    {
        ArgumentNullException.ThrowIfNull(type);
        ArgumentNullException.ThrowIfNull(origin);
        var result = new StringBuilder("{\"type\":");
        AppendString(result, type);
        result.Append(",\"challenge\":");
        AppendString(result, Base64Url.EncodeToString(challenge));
        result.Append(",\"origin\":");
        AppendString(result, origin);
        result.Append(",\"crossOrigin\":").Append(topOrigin is null ? "false" : "true");
        if (topOrigin is not null)
        {
            result.Append(",\"topOrigin\":");
            AppendString(result, topOrigin);
        }

        result.Append('}');
        return Encoding.UTF8.GetBytes(result.ToString());
    }

    // §5.8.1.1 CCDToString. UTF-8 encoding of the whole result then encodes
    // each code point that is copied as itself.
    private static void AppendString(StringBuilder result, string value)
    {
        result.Append('"');
        foreach (var rune in value.EnumerateRunes())
        {
            switch (rune.Value)
            {
                case 0x22:
                    result.Append("\\\"");
                    break;
                case 0x5C:
                    result.Append("\\\\");
                    break;
                case < 0x20:
                    result.Append("\\u").Append(rune.Value.ToString("x4", CultureInfo.InvariantCulture));
                    break;
                default:
                    result.Append(rune.ToString());
                    break;
            }
        }

        result.Append('"');
    }
}

/// <summary>The fields of a WebAuthn §6.5.4 attestation object that the client reads.</summary>
internal sealed record AttestationObject(ReadOnlyMemory<byte> Bytes, ReadOnlyMemory<byte> AuthenticatorData, ReadOnlyMemory<byte> CredentialId)
{
    public required int PublicKeyAlgorithm { get; init; }

    public required ReadOnlyMemory<byte>? SubjectPublicKeyInfo { get; init; }

    private const byte AttestedCredentialData = 0x40;

    /// <summary>Reads an attestation object whose authenticator data holds attested
    /// credential data. Null when the bytes are not one.</summary>
    /// <param name="bytes">The authenticator's CBOR attestation object.</param>
    /// <param name="anonymize">§5.1.3 attestation conveyance <c>"none"</c>: replaces
    /// the statement with the none format unless it is self attestation.</param>
    public static AttestationObject? Read(ReadOnlyMemory<byte> bytes, bool anonymize)
    {
        try
        {
            return ReadOrThrow(bytes, anonymize);
        }
        catch (Exception e) when (e is FormatException or ArgumentException or CryptographicException or OverflowException)
        {
            return null;
        }
    }

    private static AttestationObject ReadOrThrow(ReadOnlyMemory<byte> bytes, bool anonymize)
    {
        var reader = new CborReader(bytes.Span);
        string? format = null;
        var hasX5c = false;
        ReadOnlyMemory<byte>? authData = null;
        var entries = reader.ReadMapLength();
        for (var i = 0; i < entries; i++)
        {
            switch (reader.ReadText())
            {
                case "fmt":
                    format = reader.ReadText();
                    break;
                case "attStmt":
                    var members = reader.ReadMapLength();
                    for (var j = 0; j < members; j++)
                    {
                        hasX5c |= reader.PeekMajor() == 3 && reader.ReadText() == "x5c";
                        reader.Skip();
                    }

                    break;
                case "authData":
                    var (start, length) = reader.ReadBytesRange();
                    authData = bytes.Slice(start, length);
                    break;
                default:
                    reader.Skip();
                    break;
            }
        }

        if (format is null || authData is not { } data || !reader.AtEnd)
        {
            throw new FormatException("The attestation object lacks a member.");
        }

        var auth = data.Span;
        if (auth.Length < 55 || (auth[32] & AttestedCredentialData) == 0)
        {
            throw new FormatException("The authenticator data has no attested credential data.");
        }

        var aaguid = auth.Slice(37, 16);
        int idLength = BinaryPrimitives.ReadUInt16BigEndian(auth[53..]);
        var credentialId = data.Slice(55, idLength);
        var (algorithm, publicKey) = ReadCoseKey(auth[(55 + idLength)..]);
        var selfAttestation = aaguid.IndexOfAnyExcept((byte)0) < 0 && format == "packed" && !hasX5c;
        var conveyed = anonymize && format != "none" && !selfAttestation ? NoneAttestation(auth) : bytes;
        return new AttestationObject(conveyed, data, credentialId) { PublicKeyAlgorithm = algorithm, SubjectPublicKeyInfo = publicKey };
    }

    // §8.7: {"fmt": "none", "attStmt": {}, "authData": authData}.
    private static byte[] NoneAttestation(ReadOnlySpan<byte> authData)
    {
        var writer = new List<byte>(authData.Length + 32) { 0xA3 };
        WriteText(writer, "fmt");
        WriteText(writer, "none");
        WriteText(writer, "attStmt");
        writer.Add(0xA0);
        WriteText(writer, "authData");
        WriteHead(writer, 2, (ulong)authData.Length);
        writer.AddRange(authData);
        return [.. writer];
    }

    private static void WriteText(List<byte> writer, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        WriteHead(writer, 3, (ulong)bytes.Length);
        writer.AddRange(bytes);
    }

    private static void WriteHead(List<byte> writer, int major, ulong value)
    {
        var type = (byte)(major << 5);
        if (value < 24)
        {
            writer.Add((byte)(type | (byte)value));
        }
        else if (value <= byte.MaxValue)
        {
            writer.Add((byte)(type | 24));
            writer.Add((byte)value);
        }
        else if (value <= ushort.MaxValue)
        {
            writer.Add((byte)(type | 25));
            writer.Add((byte)(value >> 8));
            writer.Add((byte)value);
        }
        else
        {
            writer.Add((byte)(type | 26));
            for (var shift = 24; shift >= 0; shift -= 8)
            {
                writer.Add((byte)(value >> shift));
            }
        }
    }

    // RFC 9052 COSE_Key. §5.2.1.1: the public key is exposed for ES256, RS256 and Ed25519.
    private static (int Algorithm, ReadOnlyMemory<byte>? PublicKey) ReadCoseKey(ReadOnlySpan<byte> key)
    {
        var reader = new CborReader(key);
        long? kty = null;
        long? alg = null;
        long? crv = null;
        byte[]? x = null;
        byte[]? y = null;
        byte[]? n = null;
        byte[]? e = null;
        var entries = reader.ReadMapLength();
        for (var i = 0; i < entries; i++)
        {
            var label = reader.ReadInteger();
            switch (label)
            {
                case 1:
                    kty = reader.ReadInteger();
                    break;
                case 3:
                    alg = reader.ReadInteger();
                    break;
                case -1 when reader.PeekMajor() == 2:
                    n = reader.ReadBytes().ToArray();
                    break;
                case -1:
                    crv = reader.ReadInteger();
                    break;
                case -2 when kty == 3:
                    e = reader.ReadBytes().ToArray();
                    break;
                case -2:
                    x = reader.ReadBytes().ToArray();
                    break;
                case -3:
                    y = reader.ReadBytes().ToArray();
                    break;
                default:
                    reader.Skip();
                    break;
            }
        }

        if (alg is not { } algorithm || algorithm is < int.MinValue or > int.MaxValue)
        {
            throw new FormatException("The credential public key has no algorithm.");
        }

        byte[]? spki = (algorithm, kty, crv) switch
        {
            (-7, 2, 1) when x is { Length: 32 } && y is { Length: 32 } => Ec256(x, y),
            (-257, 3, _) when n is not null && e is not null => Rsa(n, e),
            (-8, 1, 6) when x is { Length: 32 } => [.. Ed25519Prefix, .. x],
            _ => null,
        };
        // An untyped null here would convert through T[] to an empty, non-null memory.
        ReadOnlyMemory<byte>? publicKey = spki is null ? (ReadOnlyMemory<byte>?)null : spki;
        return ((int)algorithm, publicKey);
    }

    private static ReadOnlySpan<byte> Ed25519Prefix => [0x30, 0x2A, 0x30, 0x05, 0x06, 0x03, 0x2B, 0x65, 0x70, 0x03, 0x21, 0x00];

    private static byte[] Ec256(byte[] x, byte[] y)
    {
        using var key = ECDsa.Create(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, Q = new ECPoint { X = x, Y = y } });
        return key.ExportSubjectPublicKeyInfo();
    }

    private static byte[] Rsa(byte[] modulus, byte[] exponent)
    {
        using var key = RSA.Create(new RSAParameters { Modulus = modulus, Exponent = exponent });
        return key.ExportSubjectPublicKeyInfo();
    }

    // RFC 8949 definite-length items, which CTAP2 canonical CBOR always uses.
    private ref struct CborReader(ReadOnlySpan<byte> data)
    {
        private readonly ReadOnlySpan<byte> _data = data;
        private int _position;

        public readonly bool AtEnd => _position == _data.Length;

        public readonly int PeekMajor() => _position < _data.Length ? _data[_position] >> 5 : throw new FormatException("CBOR ends early.");

        public int ReadMapLength() => checked((int)ReadHead(5));

        public string ReadText()
        {
            var length = checked((int)ReadHead(3));
            return Encoding.UTF8.GetString(Take(length));
        }

        public ReadOnlySpan<byte> ReadBytes() => Take(checked((int)ReadHead(2)));

        public (int Start, int Length) ReadBytesRange()
        {
            var length = checked((int)ReadHead(2));
            var start = _position;
            Take(length);
            return (start, length);
        }

        public long ReadInteger()
        {
            var major = PeekMajor();
            if (major is not (0 or 1))
            {
                throw new FormatException("A CBOR integer is expected.");
            }

            var value = checked((long)ReadHead(major));
            return major == 0 ? value : -1 - value;
        }

        public void Skip()
        {
            var major = PeekMajor();
            var argument = ReadHead(major);
            switch (major)
            {
                case 2 or 3:
                    Take(checked((int)argument));
                    break;
                case 4:
                    for (ulong i = 0; i < argument; i++)
                    {
                        Skip();
                    }

                    break;
                case 5:
                    for (ulong i = 0; i < argument * 2; i++)
                    {
                        Skip();
                    }

                    break;
                case 6:
                    Skip();
                    break;
            }
        }

        private ulong ReadHead(int expectedMajor)
        {
            var initial = Take(1)[0];
            if (initial >> 5 != expectedMajor)
            {
                throw new FormatException("Unexpected CBOR type.");
            }

            var info = initial & 0x1F;
            return info switch
            {
                < 24 => (ulong)info,
                24 => Take(1)[0],
                25 => BinaryPrimitives.ReadUInt16BigEndian(Take(2)),
                26 => BinaryPrimitives.ReadUInt32BigEndian(Take(4)),
                27 => BinaryPrimitives.ReadUInt64BigEndian(Take(8)),
                _ => throw new FormatException("Indefinite-length CBOR is not canonical."),
            };
        }

        private ReadOnlySpan<byte> Take(int length)
        {
            if (length < 0 || length > _data.Length - _position)
            {
                throw new FormatException("CBOR ends early.");
            }

            var slice = _data.Slice(_position, length);
            _position += length;
            return slice;
        }
    }
}
