// SPDX-License-Identifier: Apache-2.0
using System.Numerics;

namespace Starling.Js.Hosting;

/// <summary>A structured clone with no references into the source realm. Containers can form cycles.</summary>
public abstract class SerializedValue
{
    private SerializedValue() { }

    public sealed class Null : SerializedValue;
    public sealed class Undefined : SerializedValue;
    public sealed class Boolean(bool value) : SerializedValue { public bool Value { get; } = value; }
    public sealed class Number(double value) : SerializedValue { public double Value { get; } = value; }
    public sealed class Text(string value) : SerializedValue { public string Value { get; } = value; }
    public sealed class Integer(BigInteger value) : SerializedValue { public BigInteger Value { get; } = value; }
    public sealed class Date(double milliseconds) : SerializedValue { public double Milliseconds { get; } = milliseconds; }
    public sealed class Buffer(byte[] bytes) : SerializedValue { public byte[] Bytes { get; } = bytes; }
    public enum ElementType { Unknown, Int8, Uint8, Uint8Clamped, Int16, Uint16, Int32, Uint32, Float16, Float32, Float64, BigInt64, BigUint64 }
    public sealed class TypedArray : SerializedValue
    {
        public TypedArray(ElementType elementType, Buffer buffer, int byteOffset, int length)
        {
            var width = elementType switch
            {
                ElementType.Int8 or ElementType.Uint8 or ElementType.Uint8Clamped => 1,
                ElementType.Int16 or ElementType.Uint16 or ElementType.Float16 => 2,
                ElementType.Int32 or ElementType.Uint32 or ElementType.Float32 => 4,
                ElementType.Float64 or ElementType.BigInt64 or ElementType.BigUint64 => 8,
                _ => throw new ArgumentOutOfRangeException(nameof(elementType)),
            };
            if (byteOffset < 0 || byteOffset % width != 0 || byteOffset > buffer.Bytes.Length)
            {
                throw new ArgumentOutOfRangeException(nameof(byteOffset));
            }
            ArgumentOutOfRangeException.ThrowIfNegative(length);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(length, (buffer.Bytes.Length - byteOffset) / width);
            Type = elementType;
            Backing = buffer;
            ByteOffset = byteOffset;
            Length = length;
        }

        public ElementType Type { get; }
        public Buffer Backing { get; }
        public int ByteOffset { get; }
        public int Length { get; }
    }
    public sealed class DataView(Buffer buffer, int byteOffset, int byteLength) : SerializedValue
    {
        public Buffer Backing { get; } = buffer;
        public int ByteOffset { get; } = byteOffset;
        public int ByteLength { get; } = buffer.Bytes.AsSpan(byteOffset, byteLength).Length;
    }
    public sealed class Blob(byte[] bytes, string type) : SerializedValue
    {
        public byte[] Bytes { get; } = bytes;
        public string Type { get; } = type;
    }
    public sealed class File(byte[] bytes, string type, string name, long lastModified) : SerializedValue
    {
        public byte[] Bytes { get; } = bytes;
        public string Type { get; } = type;
        public string Name { get; } = name;
        public long LastModified { get; } = lastModified;
    }
    public sealed class Object : SerializedValue { public Dictionary<string, SerializedValue> Properties { get; } = []; }
    public sealed class Array(uint length) : SerializedValue
    {
        public uint Length { get; } = length;
        public Dictionary<string, SerializedValue> Properties { get; } = [];
    }
    public sealed class Map : SerializedValue { public List<(SerializedValue Key, SerializedValue Value)> Entries { get; } = []; }
    public sealed class Set : SerializedValue { public List<SerializedValue> Values { get; } = []; }
}
