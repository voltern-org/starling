using System.Buffers;

namespace Starling.Common.Image;

/// <summary>
/// A backend-neutral decoded raster image. Carries intrinsic dimensions plus a
/// tightly-packed, top-down, straight (non-premultiplied) RGBA8888 pixel
/// buffer — four bytes per pixel, row stride exactly <c>Width * 4</c>, no
/// padding.
/// </summary>
/// <remarks>
/// This type is the seam between decode and paint. It lets the engine pass
/// pixels from the decoder to the paint backend without either side naming the
/// other's concrete bitmap type.
/// <para>
/// The backing buffer may be rented from <see cref="ArrayPool{T}"/>. Callers
/// must <see cref="Dispose"/> the image once they finish reading
/// <see cref="Pixels"/> so the buffer can go back to the pool. After disposal
/// the <see cref="Pixels"/> span must not be read.
/// </para>
/// </remarks>
public sealed class DecodedImage : ImageSource, IDisposable
{
    private readonly Lock _gate = new();
    private byte[]? _buffer;
    private byte[]? _sourceBuffer;
    private int _readers;
    private volatile bool _disposed;
    private readonly bool _pooled;
    private readonly int _length;
    private DecodedImage? _owner;

    private DecodedImage(int width, int height, int intrinsicWidth, int intrinsicHeight, byte[] buffer, int length, bool pooled, ImageVersion version)
    {
        Version = version;
        Width = width;
        Height = height;
        IntrinsicWidth = intrinsicWidth;
        IntrinsicHeight = intrinsicHeight;
        _buffer = buffer;
        _length = length;
        _pooled = pooled;
    }

    /// <summary>Identifies these immutable pixels, including across canvas snapshots.</summary>
    public ImageVersion Version { get; }

    /// <summary>Pixel-buffer width in pixels (the decoded bitmap's width).</summary>
    public int Width { get; }

    /// <summary>Pixel-buffer height in pixels (the decoded bitmap's height).</summary>
    public int Height { get; }

    /// <summary>
    /// The source image's true intrinsic width in pixels. Equal to
    /// <see cref="Width"/> unless the decoder clamped the decode resolution of
    /// a very large image. When clamped, the pixel buffer is a high-quality
    /// downscale and this carries the original width. Layout and
    /// background-size math must use the intrinsic dimensions. Pixel access
    /// (strides, source rects) must use <see cref="Width"/>/<see cref="Height"/>.
    /// </summary>
    public int IntrinsicWidth { get; }

    /// <summary>
    /// The source image's true intrinsic height in pixels. See
    /// <see cref="IntrinsicWidth"/>.
    /// </summary>
    public int IntrinsicHeight { get; }

    /// <inheritdoc/>
    public override NaturalSize Natural => NaturalSize.Partial(IntrinsicWidth, IntrinsicHeight, null);

    /// <inheritdoc/>
    public override long ByteSize => (long)Width * Height * SourceFormat.SnapshotBytesPerPixel;

    /// <inheritdoc/>
    public override DecodedImage PixelsAtConcreteSize(double defaultWidth, double defaultHeight) => this;

    /// <summary>
    /// Tightly-packed, top-down, straight-alpha RGBA8888 pixels:
    /// <c>Width * Height * 4</c> bytes, row stride <c>Width * 4</c>.
    /// </summary>
    public ReadOnlyMemory<byte> Pixels
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return PixelMemory;
        }
    }

    /// <summary>The original format, before conversion to 8-bit sRGB.</summary>
    public RgbPixelFormat SourceFormat { get; private init; }

    /// <summary>The original straight-alpha RGBA pixels. For ordinary images
    /// these share the presentation buffer.</summary>
    public ReadOnlyMemory<byte> SourcePixels
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return SourceMemory;
        }
    }

    private ReadOnlyMemory<byte> SourceMemory => _sourceBuffer is { } source ? source : PixelMemory;

    private ReadOnlyMemory<byte> PixelMemory => new(
        _buffer ?? throw new ObjectDisposedException(nameof(DecodedImage)), 0, _length);

    /// <summary>Returns an independently disposable handle to this version without copying its pixels.</summary>
    public DecodedImage Retain()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var handle = new DecodedImage(Width, Height, IntrinsicWidth, IntrinsicHeight, _buffer!, _length, pooled: false, Version)
            {
                SourceFormat = SourceFormat,
                _sourceBuffer = _sourceBuffer,
            };
            // Even a retained handle can have outstanding readers when it is disposed.
            var owner = _owner ?? this;
            lock (owner._gate)
            {
                owner._readers++;
                handle._owner = owner;
            }

            return handle;
        }
    }

    /// <summary>An immutable snapshot that can travel to another realm and
    /// outlive any lease on the original decoded image.</summary>
    public DecodedImage ManagedSnapshot()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            // Pooled storage may be returned before the recipient receives
            // the message. Immutable canvas buffers already live on the heap.
            byte[] presentation = _pooled || _owner is not null ? PixelMemory.ToArray() : _buffer!;
            return new DecodedImage(Width, Height, IntrinsicWidth, IntrinsicHeight, presentation, _length, pooled: false, Version)
            {
                SourceFormat = SourceFormat,
                _sourceBuffer = _sourceBuffer,
            };
        }
    }

    /// <summary>Keeps the source pixels available until the reader releases them.</summary>
    public BorrowedPixels BorrowPixels()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var reader = new BorrowedPixels(this);
            _readers++;
            return reader;
        }
    }

    /// <summary>A read-only view that can outlive the source image.</summary>
    public sealed class BorrowedPixels : IDisposable
    {
        private DecodedImage? _image;

        internal BorrowedPixels(DecodedImage image) => _image = image;

        private DecodedImage Image => Volatile.Read(ref _image)
            ?? throw new ObjectDisposedException(nameof(BorrowedPixels));

        public ImageVersion Version => Image.Version;

        public int Width => Image.Width;

        public int Height => Image.Height;

        public ReadOnlyMemory<byte> Pixels => Image.PixelMemory;

        public RgbPixelFormat SourceFormat => Image.SourceFormat;

        public ReadOnlyMemory<byte> SourcePixels => Image.SourceMemory;

        public void Dispose()
        {
            Interlocked.Exchange(ref _image, null)?.ReleaseReader();
        }
    }

    /// <summary>
    /// Allocates a <see cref="DecodedImage"/> with a pooled backing buffer and
    /// hands the writable span to <paramref name="fill"/> so the decoder can
    /// copy pixels straight in. The span passed to <paramref name="fill"/> is
    /// exactly <c>width * height * 4</c> bytes long.
    /// </summary>
    public static DecodedImage CreatePooled(int width, int height, Action<Span<byte>> fill)
        => CreatePooled(width, height, width, height, fill);

    /// <summary>
    /// Like <see cref="CreatePooled(int,int,Action{Span{byte}})"/> but for a
    /// resolution-clamped decode: the pixel buffer is
    /// <paramref name="width"/>×<paramref name="height"/> while
    /// <paramref name="intrinsicWidth"/>/<paramref name="intrinsicHeight"/>
    /// carry the source image's true dimensions for layout.
    /// </summary>
    public static DecodedImage CreatePooled(int width, int height, int intrinsicWidth, int intrinsicHeight, Action<Span<byte>> fill)
    {
        ArgumentNullException.ThrowIfNull(fill);
        if (intrinsicWidth <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(intrinsicWidth));
        }

        if (intrinsicHeight <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(intrinsicHeight));
        }

        var length = CheckedLength(width, height);
        var buffer = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            fill(buffer.AsSpan(0, length));
        }
        catch
        {
            ArrayPool<byte>.Shared.Return(buffer);
            throw;
        }
        return new DecodedImage(width, height, intrinsicWidth, intrinsicHeight, buffer, length, pooled: true, ImageVersion.Create());
    }

    /// <summary>
    /// Wraps an already-packed RGBA8888 buffer without copying. The buffer must
    /// be at least <c>width * height * 4</c> bytes. Ownership transfers to the
    /// returned image, but the buffer counts as non-pooled and is not returned
    /// on <see cref="Dispose"/>.
    /// </summary>
    public static DecodedImage FromBuffer(int width, int height, byte[] buffer)
        => FromSnapshot(width, height, buffer, ImageVersion.Create());

    /// <summary>Transfers a packed RGBA8888 buffer without copying. The producer must
    /// use a new buffer and advance the version before changing any pixel.</summary>
    public static DecodedImage FromSnapshot(int width, int height, byte[] buffer, ImageVersion version)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        var length = CheckedLength(width, height);
        if (buffer.Length < length)
        {
            throw new ArgumentException(
                $"Buffer is {buffer.Length} bytes; need at least {length} for {width}x{height} RGBA8888.",
                nameof(buffer));
        }

        return new DecodedImage(width, height, width, height, buffer, length, pooled: false, version);
    }

    /// <summary>Transfers the original pixels and their 8-bit sRGB
    /// presentation. Both buffers remain immutable for this version.</summary>
    public static DecodedImage FromSnapshot(int width, int height, byte[] presentation, ImageVersion version,
        byte[] source, RgbPixelFormat format)
    {
        ArgumentNullException.ThrowIfNull(presentation);
        ArgumentNullException.ThrowIfNull(source);
        int length = CheckedLength(width, height);
        if (presentation.Length != length)
        {
            throw new ArgumentException("The presentation must contain one RGBA8888 pixel per point.", nameof(presentation));
        }
        if (format == default || source.LongLength != (long)width * height * format.BytesPerPixel)
        {
            throw new ArgumentException("The source must contain one wide or high-precision pixel per point.", nameof(source));
        }

        return new DecodedImage(width, height, width, height, presentation, length, pooled: false, version)
        {
            SourceFormat = format,
            _sourceBuffer = source,
        };
    }

    private static int CheckedLength(int width, int height)
    {
        if (width <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width));
        }

        if (height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(height));
        }

        var length = checked(width * height * 4);
        return length;
    }

    /// <summary>Releases the image. Outstanding readers keep its pixels until they finish.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            ReleaseBufferIfUnused();
        }
    }

    private void ReleaseReader()
    {
        lock (_gate)
        {
            _readers--;
            ReleaseBufferIfUnused();
        }
    }

    private void ReleaseBufferIfUnused()
    {
        if (!_disposed || _readers != 0)
        {
            return;
        }

        var buffer = _buffer;
        _buffer = null;
        _sourceBuffer = null;
        _owner?.ReleaseReader();
        _owner = null;
        if (buffer is not null && _pooled)
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
