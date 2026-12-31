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
    public sealed class Boxed(SerializedValue primitive) : SerializedValue
    {
        public SerializedValue Primitive { get; } = primitive;
    }
    public sealed class RegExp(string pattern, string flags) : SerializedValue
    {
        public string Pattern { get; } = pattern;
        public string Flags { get; } = flags;
    }
    public sealed class Error(string name, string? message, string? stack) : SerializedValue
    {
        public string Name { get; } = name;
        public string? Message { get; } = message;
        public string? Stack { get; } = stack;
        public SerializedValue? Cause { get; set; }
    }
    public sealed class Date(double milliseconds) : SerializedValue { public double Milliseconds { get; } = milliseconds; }
    public sealed class Buffer : SerializedValue
    {
        private byte[]? _bytes;

        public Buffer(byte[] bytes, int maxByteLength = -1) : this(bytes.Length, maxByteLength)
        {
            _bytes = bytes;
        }

        private Buffer(int length, int maxByteLength)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(length);
            MaxByteLength = maxByteLength;
            Capacity = maxByteLength == -1 ? length : maxByteLength;
            ArgumentOutOfRangeException.ThrowIfLessThan(Capacity, length);
        }

        public int MaxByteLength { get; }
        internal int Capacity { get; }
        public byte[] Bytes => _bytes ?? throw new InvalidOperationException("Buffer transfer is incomplete.");

        // Transfer snapshots are taken only after getters in the graph have run.
        public static Buffer PendingTransfer(int length, int maxByteLength) => new(length, maxByteLength);

        public void CompleteTransfer(byte[] bytes)
        {
            if (_bytes is not null || bytes.Length > Capacity || (MaxByteLength < 0 && bytes.Length != Capacity))
            {
                throw new InvalidOperationException("Invalid buffer transfer.");
            }
            _bytes = bytes;
        }
    }

    public enum ElementType { Unknown, Int8, Uint8, Uint8Clamped, Int16, Uint16, Int32, Uint32, Float16, Float32, Float64, BigInt64, BigUint64 }
    public abstract class BufferView : SerializedValue
    {
        private readonly int _width;
        private readonly int _length;

        internal BufferView(Buffer buffer, int byteOffset, int length, int width, bool lengthTracking)
        {
            // A getter can resize the source after the backing buffer has
            // been copied. The view can be out of bounds until it grows.
            if (byteOffset < 0 || byteOffset % width != 0 || byteOffset > buffer.Capacity)
            {
                throw new ArgumentOutOfRangeException(nameof(byteOffset));
            }
            ArgumentOutOfRangeException.ThrowIfNegative(length);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(length, (buffer.Capacity - byteOffset) / width);
            if (lengthTracking && buffer.MaxByteLength < 0)
            {
                throw new ArgumentException("Length tracking requires a resizable buffer.", nameof(lengthTracking));
            }
            Backing = buffer;
            ByteOffset = byteOffset;
            IsLengthTracking = lengthTracking;
            _width = width;
            _length = length;
        }

        public Buffer Backing { get; }
        public int ByteOffset { get; }
        public bool IsLengthTracking { get; }
        public bool IsOutOfBounds => ByteOffset > Backing.Bytes.Length ||
            (!IsLengthTracking && _length > (Backing.Bytes.Length - ByteOffset) / _width);
        protected int ViewLength => IsLengthTracking ? Math.Max(0, Backing.Bytes.Length - ByteOffset) / _width : _length;
    }

    public sealed class TypedArray(ElementType elementType, Buffer buffer, int byteOffset, int length, bool lengthTracking = false)
        : BufferView(buffer, byteOffset, length, Width(elementType), lengthTracking)
    {
        public ElementType Type { get; } = elementType;
        public int Length => ViewLength;

        private static int Width(ElementType elementType) => elementType switch
        {
            ElementType.Int8 or ElementType.Uint8 or ElementType.Uint8Clamped => 1,
            ElementType.Int16 or ElementType.Uint16 or ElementType.Float16 => 2,
            ElementType.Int32 or ElementType.Uint32 or ElementType.Float32 => 4,
            ElementType.Float64 or ElementType.BigInt64 or ElementType.BigUint64 => 8,
            _ => throw new ArgumentOutOfRangeException(nameof(elementType)),
        };
    }

    public sealed class DataView(Buffer buffer, int byteOffset, int byteLength, bool lengthTracking = false)
        : BufferView(buffer, byteOffset, byteLength, 1, lengthTracking)
    {
        public int ByteLength => ViewLength;
    }

    /// <summary>HTML §8.11.1. The array may also occur independently in the graph.</summary>
    public sealed class ImageData(int width, int height, Common.Image.RgbPixelFormat format, TypedArray data) : SerializedValue
    {
        public int Width { get; } = width;
        public int Height { get; } = height;
        public Common.Image.RgbPixelFormat Format { get; } = format;
        public TypedArray Data { get; } = data;
    }
    /// <summary>HTML §8.11.2. Transfer fills the placeholder after serializing the graph.</summary>
    public sealed class ImageBitmap : SerializedValue
    {
        public Common.Image.DecodedImage? Pixels { get; set; }
    }
    /// <summary>HTML §4.12.5.3. Only a canvas without a context can be transferred.</summary>
    public sealed class TransferredCanvas(string agentCluster) : SerializedValue
    {
        public string AgentCluster { get; } = agentCluster;
        public long Width { get; set; }
        public long Height { get; set; }
        public string Language { get; set; } = "";
        public bool RightToLeft { get; set; }
        public WeakReference<Dom.ICanvasElementContext>? Placeholder { get; set; }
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
    /// <summary>Web IDL §2.8.1: a <c>DOMException</c>. The sizes are set only for a <c>QuotaExceededError</c>.</summary>
    public sealed class FileList(File[] files) : SerializedValue
    {
        public IReadOnlyList<File> Files { get; } = files;
    }

    public sealed class DomException(string name, string message, double? quota, double? requested) : SerializedValue
    {
        public string Name { get; } = name;
        public string Message { get; } = message;
        public double? Quota { get; } = quota;
        public double? Requested { get; } = requested;
    }

    /// <summary>Geometry § 7: a <c>DOMPoint</c>, or a <c>DOMPointReadOnly</c> when <paramref name="mutable"/> is false.</summary>
    public sealed class Point(bool mutable, double x, double y, double z, double w) : SerializedValue
    {
        public bool Mutable { get; } = mutable;
        public double X { get; } = x;
        public double Y { get; } = y;
        public double Z { get; } = z;
        public double W { get; } = w;
    }

    /// <summary>Geometry § 7: a <c>DOMRect</c>, or a <c>DOMRectReadOnly</c> when <paramref name="mutable"/> is false.</summary>
    public sealed class Rect(bool mutable, double x, double y, double width, double height) : SerializedValue
    {
        public bool Mutable { get; } = mutable;
        public double X { get; } = x;
        public double Y { get; } = y;
        public double Width { get; } = width;
        public double Height { get; } = height;
    }

    /// <summary>Geometry § 7: a <c>DOMQuad</c>. Its points are sub-serializations, so they can be shared.</summary>
    public sealed class Quad(Point p1, Point p2, Point p3, Point p4) : SerializedValue
    {
        public Point P1 { get; } = p1;
        public Point P2 { get; } = p2;
        public Point P3 { get; } = p3;
        public Point P4 { get; } = p4;
    }

    /// <summary>Geometry § 7: a <c>DOMMatrix</c>, or a <c>DOMMatrixReadOnly</c> when not mutable.
    /// A 2D matrix keeps m11, m12, m21, m22, m41 and m42; a 3D matrix keeps all 16 elements.</summary>
    public sealed class Matrix : SerializedValue
    {
        public Matrix(bool mutable, bool is2D, double[] elements)
        {
            if (elements.Length != (is2D ? 6 : 16))
            {
                throw new ArgumentException("A 2D matrix has 6 elements and a 3D matrix has 16.", nameof(elements));
            }

            Mutable = mutable;
            Is2D = is2D;
            Elements = elements;
        }

        public bool Mutable { get; }
        public bool Is2D { get; }
        public IReadOnlyList<double> Elements { get; }
    }

    public sealed class CryptoKey(Net.Crypto.WebCryptoKey key) : SerializedValue
    {
        public Net.Crypto.WebCryptoKey Key { get; } = key;
    }
    public sealed class Object : SerializedValue { public Dictionary<string, SerializedValue> Properties { get; } = []; }
    public sealed class Array(uint length) : SerializedValue
    {
        public uint Length { get; } = length;
        public Dictionary<string, SerializedValue> Properties { get; } = [];
    }
    public sealed class Map : SerializedValue { public List<(SerializedValue Key, SerializedValue Value)> Entries { get; } = []; }
    public sealed class Set : SerializedValue { public List<SerializedValue> Values { get; } = []; }

    /// <summary>A <c>MessagePort</c> in the message's transfer list, by its
    /// index there. The receiver supplies the port that replaces it.</summary>
    public sealed class TransferredPort(int index) : SerializedValue { public int Index { get; } = index; }

    /// <summary>Index into the transferred streams, separate from MessageEvent.ports.</summary>
    public sealed class TransferredStream(int index) : SerializedValue { public int Index { get; } = index; }

    /// <summary>A Media Source Extensions <c>MediaSourceHandle</c> in the transfer list: the receiver's handle,
    /// and the agent cluster key of the sender, which only a receiver in that cluster accepts.</summary>
    public sealed class TransferredMediaSourceHandle(Dom.Media.MediaSourceHandle handle, string agentCluster) : SerializedValue
    {
        public Dom.Media.MediaSourceHandle Handle { get; } = handle;

        public string AgentCluster { get; } = agentCluster;
    }
}
