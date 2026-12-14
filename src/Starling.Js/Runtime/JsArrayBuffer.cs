namespace Starling.Js.Runtime;

/// <summary>ECMA-262 §25.1 ArrayBuffer object with pluggable [[ArrayBufferData]].</summary>
public sealed class JsArrayBuffer : JsObject
{
    private byte[] _bytes = [];
    private IJsArrayBufferStorage? _external;
    private bool _ownsBytes;

    public JsArrayBuffer(JsObject? prototype, int byteLength) : base(prototype)
    {
        if (byteLength < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(byteLength));
        }

        _bytes = new byte[byteLength];
        _ownsBytes = true;
        MaxByteLength = -1;
    }

    public JsArrayBuffer(JsObject? prototype, int byteLength, int maxByteLength) : base(prototype)
    {
        if (byteLength < 0 || maxByteLength < byteLength)
        {
            throw new ArgumentOutOfRangeException(nameof(byteLength));
        }

        _bytes = new byte[byteLength];
        _ownsBytes = true;
        MaxByteLength = maxByteLength;
    }

    private JsArrayBuffer(JsObject? prototype, IJsArrayBufferStorage storage) : base(prototype)
    {
        _external = storage;
        MaxByteLength = -1;
    }

    private JsArrayBuffer(JsObject? prototype, byte[] bytes, bool owned) : base(prototype)
    {
        _bytes = bytes;
        _ownsBytes = owned;
        MaxByteLength = -1;
    }

    /// <summary>The block of a SharedArrayBuffer (§25.2); null for an ArrayBuffer.</summary>
    internal SharedDataBlock? SharedBlock { get; private init; }

    /// <summary>True for a SharedArrayBuffer (§25.2).</summary>
    public bool IsShared => SharedBlock is not null;

    /// <summary>Creates a SharedArrayBuffer object that views <paramref name="block"/>.</summary>
    internal static JsArrayBuffer CreateShared(JsObject? prototype, SharedDataBlock block)
    {
        return new JsArrayBuffer(prototype, block) { SharedBlock = block, MaxByteLength = block.MaxByteLength };
    }

    public int ByteLength => _external?.ByteLength ?? _bytes.Length;

    /// <summary>[[ArrayBufferMaxByteLength]]; -1 for a fixed-length buffer.</summary>
    public int MaxByteLength { get; private set; }

    public bool IsResizable => MaxByteLength >= 0;

    public bool IsDetached { get; private set; }

    /// <summary>[[ArrayBufferIsImmutable]] (immutable ArrayBuffer proposal).</summary>
    public bool IsImmutable { get; private set; }

    public Span<byte> GetSpan() => _external is null ? _bytes : _external.GetSpan();

    public Span<byte> GetSpan(int start) => GetSpan()[start..];

    public Span<byte> GetSpan(int start, int length) => GetSpan().Slice(start, length);

    public static JsArrayBuffer Wrap(JsObject? prototype, byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        return new JsArrayBuffer(prototype, bytes, owned: false);
    }

    internal static JsArrayBuffer FromOwnedBytes(JsObject? prototype, byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        return new JsArrayBuffer(prototype, bytes, owned: true);
    }

    // A host can retain wrapped bytes after detachment, for example in WebAssembly memory.
    internal JsArrayBuffer? MoveOwnedStorage(JsObject prototype, int maxByteLength)
    {
        if (!_ownsBytes)
        {
            return null;
        }

        var result = new JsArrayBuffer(prototype, _bytes, owned: true) { MaxByteLength = maxByteLength };
        Detach();
        return result;
    }

    public static JsArrayBuffer Wrap(JsObject? prototype, IJsArrayBufferStorage storage)
    {
        ArgumentNullException.ThrowIfNull(storage);
        return new JsArrayBuffer(prototype, storage);
    }

    public void ReplaceBytes(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        _bytes = bytes;
        _external = null;
        _ownsBytes = false;
    }

    /// <summary>§25.1.3.5 DetachArrayBuffer — zero the data block. Callers must
    /// reject immutable buffers first. Disposes a storage that is
    /// <see cref="IDisposable"/>, since the buffer no longer reaches it.</summary>
    public void Detach()
    {
        (_external as IDisposable)?.Dispose();
        _external = null;
        _bytes = [];
        _ownsBytes = false;
        IsDetached = true;
    }

    /// <summary>§25.1.6.13 ArrayBuffer.prototype.resize step 6+ — the range and
    /// resizability checks belong to the caller.</summary>
    public void Resize(int newByteLength)
    {
        if (_ownsBytes && newByteLength == _bytes.Length)
        {
            return;
        }

        var next = new byte[newByteLength];
        var old = GetSpan();
        old[..Math.Min(old.Length, newByteLength)].CopyTo(next);
        _bytes = next;
        _external = null;
        _ownsBytes = true;
    }

    public void MarkImmutable()
    {
        IsImmutable = true;
        MaxByteLength = -1;
    }

    public override string ToString() => "[object ArrayBuffer]";
}

public interface IJsArrayBufferStorage
{
    int ByteLength { get; }

    Span<byte> GetSpan();
}
