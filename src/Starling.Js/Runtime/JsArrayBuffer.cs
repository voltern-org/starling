namespace Starling.Js.Runtime;

/// <summary>ECMA-262 §25.1 ArrayBuffer object with pluggable [[ArrayBufferData]].</summary>
public sealed class JsArrayBuffer : JsObject
{
    private static readonly ManagedArrayBufferStorage DetachedStorage = new(System.Array.Empty<byte>());

    public JsArrayBuffer(JsObject? prototype, int byteLength) : base(prototype)
    {
        if (byteLength < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(byteLength));
        }

        Storage = new ManagedArrayBufferStorage(new byte[byteLength]);
        MaxByteLength = -1;
    }

    public JsArrayBuffer(JsObject? prototype, int byteLength, int maxByteLength) : base(prototype)
    {
        if (byteLength < 0 || maxByteLength < byteLength)
        {
            throw new ArgumentOutOfRangeException(nameof(byteLength));
        }

        Storage = new ManagedArrayBufferStorage(new byte[byteLength]);
        MaxByteLength = maxByteLength;
    }

    private JsArrayBuffer(JsObject? prototype, byte[] bytes) : base(prototype)
    {
        Storage = new ManagedArrayBufferStorage(bytes);
        MaxByteLength = -1;
    }

    private JsArrayBuffer(JsObject? prototype, IJsArrayBufferStorage storage) : base(prototype)
    {
        Storage = storage;
        MaxByteLength = -1;
    }

    private IJsArrayBufferStorage Storage { get; set; }

    /// <summary>True for a SharedArrayBuffer (§25.2).</summary>
    public bool IsShared { get; private set; }

    /// <summary>Creates a SharedArrayBuffer; <paramref name="maxByteLength"/> is -1
    /// for a fixed-length buffer. Throws <see cref="OutOfMemoryException"/> when the
    /// block cannot be allocated.</summary>
    internal static JsArrayBuffer CreateShared(JsObject? prototype, int byteLength, int maxByteLength)
    {
        var buffer = maxByteLength >= 0
            ? new JsArrayBuffer(prototype, byteLength, maxByteLength)
            : new JsArrayBuffer(prototype, byteLength);
        buffer.IsShared = true;
        return buffer;
    }

    public int ByteLength => Storage.ByteLength;

    /// <summary>[[ArrayBufferMaxByteLength]]; -1 for a fixed-length buffer.</summary>
    public int MaxByteLength { get; private set; }

    public bool IsResizable => MaxByteLength >= 0;

    public bool IsDetached { get; private set; }

    /// <summary>[[ArrayBufferIsImmutable]] (immutable ArrayBuffer proposal).</summary>
    public bool IsImmutable { get; private set; }

    public Span<byte> GetSpan() => Storage.GetSpan();

    public Span<byte> GetSpan(int start) => Storage.GetSpan()[start..];

    public Span<byte> GetSpan(int start, int length) => Storage.GetSpan().Slice(start, length);

    public static JsArrayBuffer Wrap(JsObject? prototype, byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        return new JsArrayBuffer(prototype, bytes);
    }

    public static JsArrayBuffer Wrap(JsObject? prototype, IJsArrayBufferStorage storage)
    {
        ArgumentNullException.ThrowIfNull(storage);
        return new JsArrayBuffer(prototype, storage);
    }

    public void ReplaceBytes(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        Storage = new ManagedArrayBufferStorage(bytes);
    }

    /// <summary>§25.1.3.5 DetachArrayBuffer — zero the data block. Callers must
    /// reject immutable buffers first.</summary>
    public void Detach()
    {
        Storage = DetachedStorage;
        IsDetached = true;
    }

    /// <summary>§25.1.6.13 ArrayBuffer.prototype.resize step 6+ — the range and
    /// resizability checks belong to the caller.</summary>
    public void Resize(int newByteLength)
    {
        var next = new byte[newByteLength];
        var old = Storage.GetSpan();
        old[..Math.Min(old.Length, newByteLength)].CopyTo(next);
        Storage = new ManagedArrayBufferStorage(next);
    }

    public void MarkImmutable()
    {
        IsImmutable = true;
        MaxByteLength = -1;
    }

    /// <summary>Has no effect: <c>byteLength</c> is an accessor on
    /// <c>ArrayBuffer.prototype</c> that reads the current storage.</summary>
    public void RefreshByteLength()
    {
    }

    public override string ToString() => "[object ArrayBuffer]";
}

public interface IJsArrayBufferStorage
{
    int ByteLength { get; }

    Span<byte> GetSpan();
}

internal sealed class ManagedArrayBufferStorage : IJsArrayBufferStorage
{
    private readonly byte[] _bytes;

    public ManagedArrayBufferStorage(byte[] bytes)
        => _bytes = bytes ?? throw new ArgumentNullException(nameof(bytes));

    public int ByteLength => _bytes.Length;

    public Span<byte> GetSpan() => _bytes;
}
