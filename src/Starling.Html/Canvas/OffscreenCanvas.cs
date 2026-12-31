// SPDX-License-Identifier: Apache-2.0
using Starling.Common.Image;
using Starling.Dom;
using Starling.Dom.Events;
using Starling.Html.WebGL;

namespace Starling.Html.Canvas;

/// <summary>HTML §4.12.5.3 <c>OffscreenRenderingContextId</c>.</summary>
public enum OffscreenRenderingContextId
{
    TwoD,
    Bitmaprenderer,
    Webgl,
    Webgl2,
    Webgpu,
}

/// <summary>HTML §4.12.5.3 <c>OffscreenCanvas</c>: a canvas bitmap with no
/// element. It is an event target, so a WebGL context fires its context
/// events at it.</summary>
public sealed class OffscreenCanvas : EventTarget
{
    /// <summary>The largest width or height script can set: 2^53 - 1.</summary>
    public const long MaxDimension = (1L << 53) - 1;

    private readonly CanvasHost _host;
    private long _width;
    private long _height;
    private bool _detached;
    private bool _renderPending;
    private Action<Action>? _queueRender;

    /// <summary>A canvas of <paramref name="width"/> by <paramref name="height"/>.
    /// Throws <see cref="ArgumentOutOfRangeException"/> for a size outside 0
    /// to <see cref="MaxDimension"/>.</summary>
    public OffscreenCanvas(CanvasHost host, long width, long height)
    {
        ArgumentNullException.ThrowIfNull(host);
        _host = host;
        _width = Check(width);
        _height = Check(height);
    }

    /// <summary>The creating window's document for SVG references, or null in workers.</summary>
    public Document? FilterDocument { get; init; }

    /// <summary>Language and direction from the creating element or document.
    /// Transfer preserves them even when the recipient is a worker.</summary>
    public string InheritedLanguage { get; init; } = "";

    public bool InheritedRightToLeft { get; init; }

    /// <summary>A weak link to the element that displays this canvas, preserved by transfer.</summary>
    public WeakReference<ICanvasElementContext>? Placeholder { get; private set; }

    /// <summary>Connects the renderer to a placeholder on its own event loop.</summary>
    public void AttachPlaceholder(WeakReference<ICanvasElementContext> placeholder, Action<Action> queueRender)
    {
        ArgumentNullException.ThrowIfNull(placeholder);
        ArgumentNullException.ThrowIfNull(queueRender);
        Placeholder = placeholder;
        _queueRender = queueRender;
        Changed();
    }

    // Read the mutable context only on its owner thread. Send at most one
    // immutable frame for a batch of draws, even for a canvas in a worker.
    internal void Changed()
    {
        if (!_renderPending && _queueRender is { } enqueue)
        {
            _renderPending = true;
            enqueue(Publish);
        }
    }

    private void Publish()
    {
        _renderPending = false;
        if (!_detached && Placeholder?.TryGetTarget(out var target) == true && target is PlaceholderCanvas placeholder)
        {
            placeholder.Present(BitmapRenderer?.OutputSize ?? Size, Snapshot(), OriginClean);
        }
    }

    /// <summary>Validates a transfer after serialization has run script getters.</summary>
    public void ValidateTransfer()
    {
        if (_detached)
        {
            throw DomException.Create("DataCloneError", "The OffscreenCanvas was already transferred.");
        }

        if (Context is not null || WebGLContext is not null || BitmapRenderer is not null)
        {
            throw DomException.Create("InvalidStateError", "An OffscreenCanvas with a rendering context cannot be transferred.");
        }
    }

    /// <summary>Detaches the sender after a successful transfer.</summary>
    public void Detach()
    {
        ValidateTransfer();
        _detached = true;
        _width = _height = 0;
    }

    private void EnsureAttached()
    {
        if (_detached)
        {
            throw DomException.Create("InvalidStateError", "The OffscreenCanvas is detached.");
        }
    }

    /// <summary>The 2D context, or null until <see cref="GetContext"/> makes one.</summary>
    public OffscreenCanvasRenderingContext2D? Context { get; private set; }

    /// <summary>The bitmap renderer, or null until <see cref="GetContext"/> makes one.</summary>
    public ImageBitmapRenderingContext? BitmapRenderer { get; private set; }

    private bool OriginClean => Context?.OriginClean ?? BitmapRenderer?.OriginClean ?? true;

    /// <summary>The WebGL context, or null until <see cref="GetContext"/> makes one.</summary>
    public WebGLRenderingContext? WebGLContext { get; private set; }

    /// <summary>HTML §4.12.5.3: setting the width replaces the bitmap and
    /// resets the context state.</summary>
    public long Width
    {
        get => _width;
        set
        {
            EnsureAttached();
            _width = Check(value);
            Resize();
        }
    }

    public long Height
    {
        get => _height;
        set
        {
            EnsureAttached();
            _height = Check(value);
            Resize();
        }
    }

    /// <summary>
    /// HTML §4.12.5.3. The first successful call selects a 2D context, bitmap
    /// renderer or WebGL context. Other context kinds return null.
    /// </summary>
    public object? GetContext(OffscreenRenderingContextId contextId, CanvasContextSettings settings, WebGLContextAttributes webGLAttributes)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(webGLAttributes);
        EnsureAttached();
        switch (contextId)
        {
            case OffscreenRenderingContextId.TwoD when WebGLContext is null && BitmapRenderer is null:
                if (Context is null)
                {
                    Context = new OffscreenCanvasRenderingContext2D(this, _host, settings, BitmapSize(_width), BitmapSize(_height));
                    Changed();
                }

                return Context;
            case OffscreenRenderingContextId.Bitmaprenderer when Context is null && WebGLContext is null:
                if (BitmapRenderer is null)
                {
                    BitmapRenderer = ImageBitmapRenderingContext.Create(this, _host, settings.Alpha);
                    Changed();
                }

                return BitmapRenderer;
            case OffscreenRenderingContextId.Webgl when Context is null && BitmapRenderer is null:
                return WebGLContext ??= WebGLRenderingContext.Create(this, _host, webGLAttributes, BitmapSize(_width), BitmapSize(_height));
            default:
                return null;
        }
    }

    /// <summary>The bitmap size that the width and height give.</summary>
    internal (int Width, int Height) Size => (BitmapSize(_width), BitmapSize(_height));

    private void Resize()
    {
        Context?.Resize(BitmapSize(_width), BitmapSize(_height));
        WebGLContext?.Resize(BitmapSize(_width), BitmapSize(_height));
        BitmapRenderer?.ResetToSizeAttributes();
        Changed();
    }

    /// <summary>
    /// HTML §4.12.5.3 <c>transferToImageBitmap</c>: the bitmap as an
    /// <c>ImageBitmap</c>, after which the canvas holds a new transparent
    /// bitmap. Throws <c>InvalidStateError</c> without a context or when the
    /// bitmap holds no pixels.
    /// </summary>
    public ImageBitmap TransferToImageBitmap()
    {
        if (BitmapRenderer is { } renderer)
        {
            return renderer.TakeBitmap();
        }

        if (WebGLContext is { } webgl)
        {
            return webgl.TransferBitmap() ?? throw DomException.Create("InvalidStateError", "The OffscreenCanvas bitmap holds no pixels.");
        }

        if (Context is null)
        {
            throw DomException.Create("InvalidStateError", "The OffscreenCanvas has no rendering context.");
        }

        return Context.TransferBitmap() is var (pixels, originClean)
            ? ImageBitmap.Wrap(pixels, originClean)
            : throw DomException.Create("InvalidStateError", "The OffscreenCanvas bitmap holds no pixels.");
    }

    /// <summary>
    /// HTML §4.12.5.3 <c>convertToBlob</c>: the bitmap encoded as PNG, or as
    /// JPEG or WebP when <paramref name="type"/> names one. Throws
    /// <c>SecurityError</c> once content from another origin was drawn and
    /// <c>IndexSizeError</c> for a bitmap with no pixels.
    /// </summary>
    public (byte[] Bytes, string MimeType) ConvertToBlob(string type, double? quality)
    {
        ArgumentNullException.ThrowIfNull(type);
        EnsureAttached();
        if (!OriginClean)
        {
            throw DomException.Create("SecurityError", "The OffscreenCanvas holds content from another origin.");
        }

        var (width, height) = BitmapRenderer?.OutputSize ?? Size;
        if (width == 0 || height == 0)
        {
            throw DomException.Create("IndexSizeError", "The OffscreenCanvas bitmap has no pixels.");
        }

        if (!CanvasSources.IsDrawableSize(width, height))
        {
            throw DomException.Create("EncodingError", "The OffscreenCanvas bitmap is too large to encode.");
        }

        var image = Snapshot() ?? DecodedImage.FromBuffer(width, height, new byte[width * height * 4]);
        return CanvasContext2D.EncodeImage(_host, image, type, quality);
    }

    /// <summary>The bitmap as a drawing source. Throws <c>InvalidStateError</c>
    /// for a bitmap with no pixels. Gives null when it is too large to draw.</summary>
    internal CanvasImage? AsSource()
    {
        var (width, height) = BitmapRenderer?.OutputSize ?? Size;
        if (width == 0 || height == 0)
        {
            throw DomException.Create("InvalidStateError", "The OffscreenCanvas bitmap has no pixels.");
        }

        if (!CanvasSources.IsDrawableSize(width, height))
        {
            return null;
        }

        return new CanvasImage(Snapshot() ?? DecodedImage.FromBuffer(width, height, new byte[width * height * 4]), OriginClean);
    }

    private DecodedImage? Snapshot() => WebGLContext is { } webgl ? webgl.DrawingBufferImage() : BitmapRenderer?.Snapshot() ?? Context?.Snapshot();

    private static long Check(long value) =>
        value is >= 0 and <= MaxDimension ? value : throw new ArgumentOutOfRangeException(nameof(value), "The size is outside 0 to 2^53 - 1.");

    // A side too long for an int cannot hold pixels either way.
    private static int BitmapSize(long value) => (int)Math.Min(value, int.MaxValue);
}

/// <summary>HTML §4.12.5.3 <c>OffscreenCanvasRenderingContext2D</c>.</summary>
public sealed class OffscreenCanvasRenderingContext2D : CanvasContext2D
{
    internal OffscreenCanvasRenderingContext2D(OffscreenCanvas canvas, CanvasHost host, CanvasContextSettings settings, int width, int height)
        : base(host, settings, width, height)
    {
        Canvas = canvas;
    }

    /// <summary>The canvas this context draws on.</summary>
    public OffscreenCanvas Canvas { get; }

    internal void Resize(int width, int height) => ResizeBitmap(width, height);

    internal (PixelLease<DecodedImage> Pixels, bool OriginClean)? TransferBitmap() => TakeBitmap();

    private protected override Document? FilterDocument => Canvas.FilterDocument;

    private protected override string InheritedLanguage => Canvas.InheritedLanguage;

    private protected override bool InheritedRightToLeft => Canvas.InheritedRightToLeft;

    private protected override void Changed() => Canvas.Changed();
}
