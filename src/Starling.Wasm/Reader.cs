// SPDX-License-Identifier: Apache-2.0
using System.Text;

namespace Starling.Wasm;

sealed class Reader
{
    static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    readonly byte[] data;
    int pos;
    int limit;

    public Reader(ReadOnlyMemory<byte> binary) : this(binary.ToArray())
    {
    }

    internal Reader(byte[] stableBytes)
    {
        data = stableBytes;
        limit = data.Length;
    }

    public int Position => pos;
    public bool Eof => pos >= limit;
    int Remaining => limit - pos;

    public byte ReadByte()
    {
        if (pos >= limit)
        {
            throw new MalformedException("unexpected end");
        }

        return data[pos++];
    }

    public uint ReadU32()
    {
        byte b = ReadByte();
        if ((b & 0x80) == 0)
        {
            return b;
        }

        uint result = (uint)(b & 0x7F);
        int shift = 7;
        while (true)
        {
            b = ReadByte();
            result |= (uint)(b & 0x7F) << shift;
            if (shift >= 25 && (b >> (32 - shift)) != 0)
            {
                throw new MalformedException("integer too large");
            }

            shift += 7;
            if ((b & 0x80) == 0)
            {
                return result;
            }
        }
    }

    public ulong ReadU64()
    {
        byte b = ReadByte();
        if ((b & 0x80) == 0)
        {
            return b;
        }

        ulong result = (ulong)(b & 0x7F);
        int shift = 7;
        while (true)
        {
            b = ReadByte();
            result |= (ulong)(b & 0x7F) << shift;
            if (shift >= 57 && (b >> (64 - shift)) != 0)
            {
                throw new MalformedException("integer too large");
            }

            shift += 7;
            if ((b & 0x80) == 0)
            {
                return result;
            }
        }
    }

    public int ReadI32()
    {
        byte b = ReadByte();
        if ((b & 0x80) == 0)
        {
            return (b << 25) >> 25;
        }

        int result = b & 0x7F;
        int shift = 7;
        while (true)
        {
            b = ReadByte();
            result |= (b & 0x7F) << shift;
            if (shift >= 25)
            {
                bool continuation = (b & 0x80) != 0;
                int signAndUnused = (sbyte)(b << 1) >> (32 - shift);
                if (continuation || (signAndUnused != 0 && signAndUnused != -1))
                {
                    throw new MalformedException("integer too large");
                }

                return result;
            }
            shift += 7;
            if ((b & 0x80) == 0)
            {
                break;
            }
        }
        int ashift = 32 - shift;
        return (result << ashift) >> ashift;
    }

    public long ReadI64()
    {
        long result = 0;
        int shift = 0;
        while (true)
        {
            byte b = ReadByte();
            result |= (long)(b & 0x7F) << shift;
            if (shift >= 57)
            {
                bool continuation = (b & 0x80) != 0;
                int signAndUnused = (sbyte)(b << 1) >> (64 - shift);
                if (continuation || (signAndUnused != 0 && signAndUnused != -1))
                {
                    throw new MalformedException("integer too large");
                }

                return result;
            }
            shift += 7;
            if ((b & 0x80) == 0)
            {
                int ashift = 64 - shift;
                return (result << ashift) >> ashift;
            }
        }
    }

    public ulong ReadF32Bits()
    {
        if (Remaining < 4)
        {
            throw new MalformedException("unexpected end");
        }

        uint bits = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(pos, 4));
        pos += 4;
        return bits;
    }

    public ulong ReadF64Bits()
    {
        if (Remaining < 8)
        {
            throw new MalformedException("unexpected end");
        }

        ulong bits = System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(pos, 8));
        pos += 8;
        return bits;
    }

    public uint ReadFixedU32()
    {
        if (Remaining < 4)
        {
            throw new MalformedException("unexpected end");
        }

        uint value = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(pos, 4));
        pos += 4;
        return value;
    }

    public uint ReadCount()
    {
        uint count = ReadU32();
        if (count > (uint)Remaining)
        {
            throw new MalformedException("unexpected end");
        }

        return count;
    }

    public string ReadName()
    {
        uint count = ReadU32();
        if (count > (uint)Remaining)
        {
            throw new MalformedException("unexpected end");
        }

        var bytes = data.AsSpan(pos, (int)count);
        pos += (int)count;
        try
        {
            return Utf8.GetString(bytes);
        }
        catch (ArgumentException)
        {
            throw new MalformedException("malformed UTF-8");
        }
    }

    public byte[] ReadByteVec()
    {
        uint count = ReadU32();
        if (count > (uint)Remaining)
        {
            throw new MalformedException("unexpected end");
        }

        var bytes = data.AsSpan(pos, (int)count).ToArray();
        pos += (int)count;
        return bytes;
    }

    public void Skip(uint count)
    {
        if (count > Remaining)
        {
            throw new MalformedException("unexpected end");
        }

        pos += (int)count;
    }

    public void SkipRest() => pos = limit;

    public void Section(uint size, Action body)
    {
        if (size > (uint)Remaining)
        {
            throw new MalformedException("unexpected end");
        }

        int saved = limit;
        limit = pos + (int)size;
        body();
        if (pos != limit)
        {
            throw new MalformedException("section size mismatch");
        }

        limit = saved;
    }
}
