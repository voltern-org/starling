// SPDX-License-Identifier: Apache-2.0
using System.Buffers.Binary;
using System.IO.Hashing;

namespace Starling.Bindings.Streams;

// GZipStream accepts concatenated members. The Compression Standard §3 requires
// exactly one, so frame a raw DeflateStream according to RFC 1952 §2.3.
internal sealed class GzipMember
{
    private const int HeaderCrc = 2;
    private const int Extra = 4;
    private const int Name = 8;
    private const int Comment = 16;

    private readonly Crc32 _crc = new();
    private readonly byte[] _trailer = new byte[8];
    private int _headerBytes;
    private int _flags;
    private int _extraLength;
    private int _headerCrcBytes;
    private int _trailerBytes;
    private uint _size;

    public bool TrailerComplete => _trailerBytes == _trailer.Length;

    public ReadOnlySpan<byte> ReadHeader(ReadOnlySpan<byte> bytes)
    {
        while (!bytes.IsEmpty && (_headerBytes < 10 || _flags != 0))
        {
            byte b = bytes[0];
            int consumed = 1;
            if (_headerBytes < 10)
            {
                if ((_headerBytes == 0 && b != 0x1f) || (_headerBytes == 1 && b != 0x8b) ||
                    (_headerBytes == 2 && b != 8) || (_headerBytes == 3 && b >= 32))
                {
                    throw new InvalidDataException();
                }

                if (_headerBytes == 3)
                {
                    _flags = b & (HeaderCrc | Extra | Name | Comment);
                }

                _headerBytes++;
            }
            else if ((_flags & Extra) != 0)
            {
                if (_headerBytes == 10)
                {
                    _extraLength = b;
                    _headerBytes++;
                }
                else if (_headerBytes == 11)
                {
                    _extraLength |= b << 8;
                    _headerBytes++;
                }
                else
                {
                    consumed = Math.Min(_extraLength, bytes.Length);
                    _extraLength -= consumed;
                }

                if (_headerBytes == 12 && _extraLength == 0)
                {
                    _flags &= ~Extra;
                }
            }
            else if ((_flags & (Name | Comment)) != 0)
            {
                int terminator = bytes.IndexOf((byte)0);
                if (terminator < 0)
                {
                    consumed = bytes.Length;
                }
                else
                {
                    consumed = terminator + 1;
                    _flags &= (_flags & Name) != 0 ? ~Name : ~Comment;
                }
            }
            else
            {
                if (b != (byte)(_crc.GetCurrentHashAsUInt32() >> (8 * _headerCrcBytes)))
                {
                    throw new InvalidDataException();
                }

                _headerCrcBytes++;
                if (_headerCrcBytes == 2)
                {
                    _flags = 0;
                    _crc.Reset();
                }

                bytes = bytes[1..];
                continue;
            }

            _crc.Append(bytes[..consumed]);
            bytes = bytes[consumed..];
            if (_headerBytes >= 10 && _flags == 0)
            {
                _crc.Reset();
            }
        }

        return bytes;
    }

    public void Append(ReadOnlySpan<byte> output)
    {
        _crc.Append(output);
        _size = unchecked(_size + (uint)output.Length);
    }

    public ReadOnlySpan<byte> ReadTrailer(ReadOnlySpan<byte> bytes)
    {
        int count = Math.Min(bytes.Length, _trailer.Length - _trailerBytes);
        bytes[..count].CopyTo(_trailer.AsSpan(_trailerBytes));
        _trailerBytes += count;
        if (TrailerComplete && (BinaryPrimitives.ReadUInt32LittleEndian(_trailer) != _crc.GetCurrentHashAsUInt32() ||
            BinaryPrimitives.ReadUInt32LittleEndian(_trailer.AsSpan(4)) != _size))
        {
            throw new InvalidDataException();
        }

        return bytes[count..];
    }
}
