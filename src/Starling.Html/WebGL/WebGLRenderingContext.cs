// SPDX-License-Identifier: Apache-2.0
using Starling.Common.Image;
using Starling.Dom;
using Starling.Html.Canvas;

namespace Starling.Html.WebGL;

/// <summary>
/// WebGL 1.0 <c>WebGLRenderingContext</c>, rendered on the CPU. Shaders
/// compile to managed code, and the drawing buffer is a Starling bitmap that
/// paint, <c>toDataURL</c> and <c>drawImage</c> read like a 2D canvas.
/// </summary>
public sealed partial class WebGLRenderingContext : ICanvasElementContext
{
    /// <summary>The largest drawing buffer, texture and renderbuffer side.</summary>
    public const int MaxSize = 4096;

    private readonly CanvasHost _host;
    private WebGLVertexArrayObjectOES _defaultVertexArray;
    private readonly float[][] _currentAttributes = new float[GlslLimits.MaxVertexAttribs][];
    private readonly WebGLTexture?[] _textures2D = new WebGLTexture?[GlslLimits.MaxCombinedTextureImageUnits];
    private readonly WebGLTexture?[] _texturesCube = new WebGLTexture?[GlslLimits.MaxCombinedTextureImageUnits];
    private PixelLease<WebGLImage>? _drawingBuffer;
    private DecodedImage? _snapshot;
    private PixelLease<DecodedImage>? _presented;
    private bool _drawnSincePresent;
    private bool _presentQueued;
    private int _error;
    private WebGLBuffer? _arrayBuffer;
    private WebGLVertexArrayObjectOES _vertexArray;
    private WebGLFramebuffer? _framebuffer;
    private WebGLRenderbuffer? _renderbuffer;
    private WebGLProgram? _program;
    private int _activeTexture;

    private WebGLRenderingContext(CanvasHost host, Element? element, OffscreenCanvas? offscreen, WebGLContextAttributes requested)
    {
        _host = host;
        Element = element;
        Offscreen = offscreen;
        // No multisampling: antialias reads back as false. A stencil or depth
        // buffer is always 8 or 16 bits deep when asked for.
        Attributes = requested with { Antialias = false };
        _vertexArray = _defaultVertexArray = new WebGLVertexArrayObjectOES(this);
        for (var i = 0; i < _currentAttributes.Length; i++)
        {
            _currentAttributes[i] = [0, 0, 0, 1];
        }
    }

    /// <summary>The canvas element, or null for an <c>OffscreenCanvas</c> context.</summary>
    public Element? Element { get; }

    /// <summary>The offscreen canvas, or null for an element context.</summary>
    public OffscreenCanvas? Offscreen { get; }

    public WebGLContextAttributes Attributes { get; }

    public int DrawingBufferWidth { get; private set; }

    public int DrawingBufferHeight { get; private set; }

    /// <summary>The sized format of the drawing buffer: RGBA8 or RGB8 from the
    /// <c>alpha</c> attribute, or the format of the last successful
    /// <c>drawingBufferStorage</c>. A canvas resize keeps it.</summary>
    public int DrawingBufferFormat { get; private set; }

    internal State Gl { get; private set; } = new();

    /// <summary>
    /// HTML §4.12.5 <c>getContext("webgl")</c>: the element's WebGL context,
    /// made on the first call. Null when the element has a context of another
    /// kind or the page's pixel budget has no room for the drawing buffer.
    /// </summary>
    public static WebGLRenderingContext? GetOrCreate(Element canvas, CanvasHost host, WebGLContextAttributes attributes)
    {
        ArgumentNullException.ThrowIfNull(canvas);
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(attributes);
        if (CanvasElements.ContextOf(canvas) is { } existing)
        {
            return existing as WebGLRenderingContext;
        }

        var context = new WebGLRenderingContext(host, canvas, null, attributes);
        var (width, height) = CanvasRenderingContext2D.SizeOf(canvas);
        if (!context.AllocateDrawingBuffer(width, height, context.InitialDrawingBufferFormat))
        {
            return null;
        }

        return CanvasElements.Bind(canvas, context) as WebGLRenderingContext;
    }

    internal static WebGLRenderingContext? Create(OffscreenCanvas canvas, CanvasHost host, WebGLContextAttributes attributes, int width, int height)
    {
        var context = new WebGLRenderingContext(host, null, canvas, attributes);
        return context.AllocateDrawingBuffer(width, height, context.InitialDrawingBufferFormat) ? context : null;
    }

    /// <summary>
    /// Queues a step of HTML "update the rendering" on the page's event loop.
    /// The host sets it for an element context. With it, a context whose
    /// <c>preserveDrawingBuffer</c> is false presents and clears its drawing
    /// buffer in the rendering update after a draw (WebGL 1.0 §2.2). Without
    /// it, the buffer is never presented and keeps its contents.
    /// </summary>
    public Action<Action>? QueueRenderingStep { get; set; }

    /// <summary>The image the page paints for the canvas: the drawing buffer
    /// while it holds a frame that was not presented, else the last presented
    /// frame.</summary>
    public DecodedImage? Snapshot() => _drawnSincePresent || _presented?.Pixels is not { } presented ? DrawingBufferImage() : presented;

    /// <summary>The drawing buffer as straight-alpha pixels in top-down rows,
    /// or null while it is gone. <c>toDataURL</c>, <c>toBlob</c> and
    /// <c>drawImage</c> read it.</summary>
    public DecodedImage? DrawingBufferImage()
    {
        if (_snapshot is { } cached)
        {
            return cached;
        }

        if (_drawingBuffer?.Pixels is not { } buffer)
        {
            return null;
        }

        // An SRGB8_ALPHA8 buffer already stores the sRGB encoding that the
        // page composites. An RGBA16F buffer holds values in the same space,
        // so it only clamps them to [0, 1].
        var (width, height) = (buffer.Width, buffer.Height);
        var pixels = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
        {
            var row = pixels.AsSpan(y * width * 4, width * 4);
            var from = (height - 1 - y) * width * 4;
            if (buffer.Floats is { } floats)
            {
                for (var i = 0; i < row.Length; i++)
                {
                    row[i] = (byte)MathF.Round(Math.Clamp(floats[from + i], 0, 1) * 255);
                }
            }
            else
            {
                buffer.Color.AsSpan(from, width * 4).CopyTo(row);
            }
        }

        if (!Attributes.Alpha)
        {
            for (var i = 3; i < pixels.Length; i += 4)
            {
                pixels[i] = 255;
            }
        }
        else if (Attributes.PremultipliedAlpha)
        {
            for (var i = 0; i < pixels.Length; i += 4)
            {
                var alpha = pixels[i + 3];
                if (alpha is not (0 or 255))
                {
                    for (var c = 0; c < 3; c++)
                    {
                        pixels[i + c] = (byte)Math.Min(255, (pixels[i + c] * 255 + alpha / 2) / alpha);
                    }
                }
            }
        }

        return _snapshot = DecodedImage.FromBuffer(width, height, pixels);
    }

    /// <summary>HTML §4.12.5.3 <c>transferToImageBitmap</c> for a WebGL
    /// context: the drawing buffer as a bitmap, after which the buffer is
    /// cleared. Null when it holds no pixels or the pixel budget has no room.</summary>
    internal ImageBitmap? TransferBitmap()
    {
        if (DrawingBufferImage() is not { } image || _host.Pixels.TryLease(image, ImageBitmap.BytesOf(image)) is not { } lease)
        {
            return null;
        }

        ClearDrawingBuffer();
        Changed();
        return ImageBitmap.Wrap(lease, originClean: true);
    }

    // Resets the color, depth and stencil of the drawing buffer to their
    // initial values, whatever the masks and the scissor are.
    private void ClearDrawingBuffer()
    {
        if (_drawingBuffer?.Pixels is { } buffer)
        {
            var fresh = WebGLImage.ForDrawingBuffer(buffer.Width, buffer.Height, DrawingBufferFormat, buffer.Depth is not null, buffer.Stencil is not null);
            fresh.Color.AsSpan().CopyTo(buffer.Color);
            fresh.Floats.AsSpan().CopyTo(buffer.Floats);
            fresh.Depth?.AsSpan().CopyTo(buffer.Depth);
            fresh.Stencil?.AsSpan().CopyTo(buffer.Stencil);
        }
    }

    // WebGL 1.0 §2.2: a draw to the drawing buffer makes the next compositing
    // operation present it. The rendering update stands for that operation.
    private void NoteDrawnFrame()
    {
        _drawnSincePresent = true;
        if (Attributes.PreserveDrawingBuffer || _presentQueued || QueueRenderingStep is not { } queue)
        {
            return;
        }

        _presentQueued = true;
        queue(Present);
    }

    private void Present()
    {
        _presentQueued = false;
        if (!_drawnSincePresent)
        {
            return;
        }

        // The presented frame counts against the pixel budget. When it does
        // not fit, the buffer stays as if preserveDrawingBuffer were true.
        if (DrawingBufferImage() is not { } image || _host.Pixels.TryLease(image, ImageBitmap.BytesOf(image)) is not { } lease)
        {
            return;
        }

        _presented?.Release();
        _presented = lease;
        _drawnSincePresent = false;
        ClearDrawingBuffer();
        _snapshot = null;
    }

    /// <summary>HTML §4.12.5: a canvas size change replaces the drawing buffer.
    /// The viewport and the other state stay.</summary>
    public void ResetToSizeAttributes()
    {
        // A lost context has no drawing buffer; restoring it makes one.
        if (Element is { } element && !_lost)
        {
            var (width, height) = CanvasRenderingContext2D.SizeOf(element);
            AllocateDrawingBuffer(width, height, DrawingBufferFormat);
        }
    }

    internal void Resize(int width, int height)
    {
        if (!_lost)
        {
            AllocateDrawingBuffer(width, height, DrawingBufferFormat);
        }
    }

    /// <summary>
    /// WebGL 1.0 §2.2 <c>drawingBufferStorage</c>: replaces the drawing
    /// buffer with a cleared one of the sized format and size, as a canvas
    /// resize would. RGBA8 is always valid; SRGB8_ALPHA8_EXT and RGBA16F_EXT
    /// are valid while <c>renderbufferStorage</c> accepts them. The canvas
    /// <c>width</c> and <c>height</c> attributes keep their values.
    /// </summary>
    public void DrawingBufferStorage(int sizedFormat, int width, int height)
    {
        if (!Attributes.Alpha)
        {
            Error(GL.INVALID_OPERATION);
            return;
        }

        if (!(sizedFormat == GLExt.RGBA8 || (sizedFormat == GLExt.SRGB8_ALPHA8_EXT && _srgb is not null)
            || (sizedFormat == GLExt.RGBA16F_EXT && _colorBufferHalfFloat is not null)))
        {
            Error(GL.INVALID_ENUM);
            return;
        }

        // unsigned long arrives wrapped to int, so a negative value is above 2^31.
        if ((uint)width > MaxSize || (uint)height > MaxSize)
        {
            Error(GL.INVALID_VALUE);
            return;
        }

        if (!AllocateDrawingBuffer(width, height, sizedFormat))
        {
            Error(GL.OUT_OF_MEMORY);
        }
    }

    // WebGL 1.0 §5.14.1: drawingBufferFormat starts as RGBA8 or RGB8.
    private int InitialDrawingBufferFormat => Attributes.Alpha ? GLExt.RGBA8 : GLExt.RGB8;

    // WebGL 1.0 §2.2: a buffer larger than the implementation allows shrinks
    // and keeps its aspect ratio.
    private bool AllocateDrawingBuffer(int width, int height, int sizedFormat)
    {
        if (width > MaxSize || height > MaxSize)
        {
            var scale = Math.Min((double)MaxSize / width, (double)MaxSize / height);
            (width, height) = (Math.Max(1, (int)(width * scale)), Math.Max(1, (int)(height * scale)));
        }

        var (depth, stencil) = (Attributes.Depth, Attributes.Stencil);
        var bytes = WebGLImage.BytesFor(width, height, sizedFormat, depth, stencil);
        WebGLImage Allocate() => WebGLImage.ForDrawingBuffer(width, height, sizedFormat, depth, stencil);

        // Only this context holds the drawing buffer. Reuse its charge when possible.
        var lease = _drawingBuffer is { } current && bytes <= current.Bytes
            ? current.MoveTo(Allocate(), bytes)
            : _host.Pixels.TryLease(bytes, Allocate);
        if (lease is null)
        {
            return false;
        }

        _drawingBuffer?.Release();
        _drawingBuffer = lease;
        _presented?.Release();
        _presented = null;
        _drawnSincePresent = false;
        DrawingBufferFormat = sizedFormat;
        (DrawingBufferWidth, DrawingBufferHeight) = (width, height);
        if (!Gl.ViewportSet)
        {
            Gl.Viewport = (0, 0, width, height);
            Gl.Scissor = (0, 0, width, height);
            Gl.ViewportSet = true;
        }

        Changed();
        return true;
    }

    private void Changed()
    {
        _snapshot = null;
        if (Element is { } element)
        {
            CanvasElements.NoteContentChanged(element);
        }
        else
        {
            Offscreen?.Changed();
        }
    }

    // OpenGL ES 2.0 §2.5: only the first error since the last getError stays.
    private void Error(int code)
    {
        if (_error == GL.NO_ERROR)
        {
            _error = code;
        }
    }

    public int GetError()
    {
        var error = _error;
        _error = GL.NO_ERROR;
        return error;
    }

    /// <summary>True for an object of this context that no context loss
    /// invalidated, while the context is not lost.</summary>
    internal bool IsCurrent(WebGLObject value) => !_lost && ReferenceEquals(value.Context, this) && value.ContextGeneration == ContextGeneration;

    /// <summary>WebGL 1.0 §5.14: an object from another context, or one that a
    /// context loss invalidated, is an INVALID_OPERATION error.</summary>
    private bool Owns(WebGLObject? value)
    {
        if (value is null || IsCurrent(value))
        {
            return true;
        }

        Error(GL.INVALID_OPERATION);
        return false;
    }

    // The same check for an object that must also not be deleted.
    private bool Live(WebGLObject? value)
    {
        if (!Owns(value))
        {
            return false;
        }

        if (value is { Deleted: true })
        {
            Error(GL.INVALID_OPERATION);
            return false;
        }

        return true;
    }

    public void Finish()
    {
    }

    public void Flush()
    {
    }

    public void Hint(int target, int mode)
    {
        var derivativeHint = target == FragmentShaderDerivativeHint && _standardDerivatives is not null;
        if (target != GL.GENERATE_MIPMAP_HINT && !derivativeHint)
        {
            Error(GL.INVALID_ENUM);
            return;
        }

        if (mode is not (GL.FASTEST or GL.NICEST or GL.DONT_CARE))
        {
            Error(GL.INVALID_ENUM);
            return;
        }

        if (derivativeHint)
        {
            Gl.DerivativeHint = mode;
        }
        else
        {
            Gl.MipmapHint = mode;
        }
    }

    public void ActiveTexture(int texture)
    {
        var unit = texture - GL.TEXTURE0;
        if (unit < 0 || unit >= GlslLimits.MaxCombinedTextureImageUnits)
        {
            Error(GL.INVALID_ENUM);
            return;
        }

        _activeTexture = unit;
    }

    private static bool IsCapability(int cap) => cap is GL.BLEND or GL.CULL_FACE or GL.DEPTH_TEST or GL.DITHER or GL.POLYGON_OFFSET_FILL
        or GL.SAMPLE_ALPHA_TO_COVERAGE or GL.SAMPLE_COVERAGE or GL.SCISSOR_TEST or GL.STENCIL_TEST;

    public void Enable(int cap) => SetCapability(cap, true);

    public void Disable(int cap) => SetCapability(cap, false);

    private void SetCapability(int cap, bool on)
    {
        if (!IsCapability(cap))
        {
            Error(GL.INVALID_ENUM);
            return;
        }

        if (on)
        {
            Gl.Enabled.Add(cap);
        }
        else
        {
            Gl.Enabled.Remove(cap);
        }
    }

    public bool IsEnabled(int cap)
    {
        if (_lost)
        {
            return false;
        }

        if (!IsCapability(cap))
        {
            Error(GL.INVALID_ENUM);
            return false;
        }

        return Gl.Enabled.Contains(cap);
    }

    public void BlendColor(float red, float green, float blue, float alpha) =>
        Gl.BlendColor = UnclampedColors ? [red, green, blue, alpha] : [Math.Clamp(red, 0, 1), Math.Clamp(green, 0, 1), Math.Clamp(blue, 0, 1), Math.Clamp(alpha, 0, 1)];

    public void BlendEquation(int mode) => BlendEquationSeparate(mode, mode);

    public void BlendEquationSeparate(int modeRGB, int modeAlpha)
    {
        if (!IsBlendEquation(modeRGB) || !IsBlendEquation(modeAlpha))
        {
            Error(GL.INVALID_ENUM);
            return;
        }

        (Gl.BlendEquationRgb, Gl.BlendEquationAlpha) = (modeRGB, modeAlpha);
    }

    private bool IsBlendEquation(int mode) =>
        mode is GL.FUNC_ADD or GL.FUNC_SUBTRACT or GL.FUNC_REVERSE_SUBTRACT || (_blendMinmax is not null && mode is BlendMin or BlendMax);

    public void BlendFunc(int sfactor, int dfactor) => BlendFuncSeparate(sfactor, dfactor, sfactor, dfactor);

    public void BlendFuncSeparate(int srcRGB, int dstRGB, int srcAlpha, int dstAlpha)
    {
        if (!IsBlendFactor(srcRGB, source: true) || !IsBlendFactor(dstRGB, source: false) || !IsBlendFactor(srcAlpha, source: true) || !IsBlendFactor(dstAlpha, source: false))
        {
            Error(GL.INVALID_ENUM);
            return;
        }

        // WebGL 1.0 §6.13: constant color and constant alpha factors cannot be combined.
        if (IsConstantColor(srcRGB) && IsConstantAlpha(dstRGB) || IsConstantAlpha(srcRGB) && IsConstantColor(dstRGB))
        {
            Error(GL.INVALID_OPERATION);
            return;
        }

        (Gl.BlendSrcRgb, Gl.BlendDstRgb, Gl.BlendSrcAlpha, Gl.BlendDstAlpha) = (srcRGB, dstRGB, srcAlpha, dstAlpha);
    }

    private static bool IsConstantColor(int factor) => factor is GL.CONSTANT_COLOR or GL.ONE_MINUS_CONSTANT_COLOR;

    private static bool IsConstantAlpha(int factor) => factor is GL.CONSTANT_ALPHA or GL.ONE_MINUS_CONSTANT_ALPHA;

    private static bool IsBlendFactor(int factor, bool source) => factor is GL.ZERO or GL.ONE or GL.SRC_COLOR or GL.ONE_MINUS_SRC_COLOR or GL.DST_COLOR
        or GL.ONE_MINUS_DST_COLOR or GL.SRC_ALPHA or GL.ONE_MINUS_SRC_ALPHA or GL.DST_ALPHA or GL.ONE_MINUS_DST_ALPHA or GL.CONSTANT_COLOR
        or GL.ONE_MINUS_CONSTANT_COLOR or GL.CONSTANT_ALPHA or GL.ONE_MINUS_CONSTANT_ALPHA || (source && factor == GL.SRC_ALPHA_SATURATE);

    public void ClearColor(float red, float green, float blue, float alpha) =>
        Gl.ClearColor = UnclampedColors ? [red, green, blue, alpha] : [Math.Clamp(red, 0, 1), Math.Clamp(green, 0, 1), Math.Clamp(blue, 0, 1), Math.Clamp(alpha, 0, 1)];

    public void ClearDepth(float depth) => Gl.ClearDepth = Math.Clamp(depth, 0, 1);

    public void ClearStencil(int s) => Gl.ClearStencil = s;

    public void ColorMask(bool red, bool green, bool blue, bool alpha) => Gl.ColorMask = [red, green, blue, alpha];

    public void CullFace(int mode)
    {
        if (mode is not (GL.FRONT or GL.BACK or GL.FRONT_AND_BACK))
        {
            Error(GL.INVALID_ENUM);
            return;
        }

        Gl.CullFace = mode;
    }

    public void FrontFace(int mode)
    {
        if (mode is not (GL.CW or GL.CCW))
        {
            Error(GL.INVALID_ENUM);
            return;
        }

        Gl.FrontFace = mode;
    }

    public void DepthFunc(int func)
    {
        if (!IsCompareFunction(func))
        {
            Error(GL.INVALID_ENUM);
            return;
        }

        Gl.DepthFunc = func;
    }

    private static bool IsCompareFunction(int func) => func is GL.NEVER or GL.LESS or GL.EQUAL or GL.LEQUAL or GL.GREATER or GL.NOTEQUAL or GL.GEQUAL or GL.ALWAYS;

    public void DepthMask(bool flag) => Gl.DepthMask = flag;

    public void DepthRange(float zNear, float zFar)
    {
        // WebGL 1.0 §6.12: the near value may not exceed the far value.
        if (zNear > zFar)
        {
            Error(GL.INVALID_OPERATION);
            return;
        }

        Gl.DepthRange = (Math.Clamp(zNear, 0, 1), Math.Clamp(zFar, 0, 1));
    }

    public void LineWidth(float width)
    {
        if (!(width > 0))
        {
            Error(GL.INVALID_VALUE);
            return;
        }

        Gl.LineWidth = width;
    }

    public void PolygonOffset(float factor, float units) => Gl.PolygonOffset = (factor, units);

    public void SampleCoverage(float value, bool invert) => Gl.SampleCoverage = (Math.Clamp(value, 0, 1), invert);

    public void Scissor(int x, int y, int width, int height)
    {
        if (width < 0 || height < 0)
        {
            Error(GL.INVALID_VALUE);
            return;
        }

        Gl.Scissor = (x, y, width, height);
    }

    public void Viewport(int x, int y, int width, int height)
    {
        if (width < 0 || height < 0)
        {
            Error(GL.INVALID_VALUE);
            return;
        }

        Gl.Viewport = (x, y, Math.Min(width, MaxSize), Math.Min(height, MaxSize));
    }

    public void StencilFunc(int func, int @ref, int mask) => StencilFuncSeparate(GL.FRONT_AND_BACK, func, @ref, mask);

    public void StencilFuncSeparate(int face, int func, int @ref, int mask)
    {
        if (!IsFace(face) || !IsCompareFunction(func))
        {
            Error(GL.INVALID_ENUM);
            return;
        }

        if (face != GL.BACK)
        {
            Gl.StencilFront = Gl.StencilFront with { Func = func, Ref = @ref, ValueMask = mask };
        }

        if (face != GL.FRONT)
        {
            Gl.StencilBack = Gl.StencilBack with { Func = func, Ref = @ref, ValueMask = mask };
        }
    }

    public void StencilMask(int mask) => StencilMaskSeparate(GL.FRONT_AND_BACK, mask);

    public void StencilMaskSeparate(int face, int mask)
    {
        if (!IsFace(face))
        {
            Error(GL.INVALID_ENUM);
            return;
        }

        if (face != GL.BACK)
        {
            Gl.StencilFront = Gl.StencilFront with { WriteMask = mask };
        }

        if (face != GL.FRONT)
        {
            Gl.StencilBack = Gl.StencilBack with { WriteMask = mask };
        }
    }

    public void StencilOp(int fail, int zfail, int zpass) => StencilOpSeparate(GL.FRONT_AND_BACK, fail, zfail, zpass);

    public void StencilOpSeparate(int face, int fail, int zfail, int zpass)
    {
        if (!IsFace(face) || !IsStencilOp(fail) || !IsStencilOp(zfail) || !IsStencilOp(zpass))
        {
            Error(GL.INVALID_ENUM);
            return;
        }

        if (face != GL.BACK)
        {
            Gl.StencilFront = Gl.StencilFront with { Fail = fail, DepthFail = zfail, Pass = zpass };
        }

        if (face != GL.FRONT)
        {
            Gl.StencilBack = Gl.StencilBack with { Fail = fail, DepthFail = zfail, Pass = zpass };
        }
    }

    private static bool IsFace(int face) => face is GL.FRONT or GL.BACK or GL.FRONT_AND_BACK;

    private static bool IsStencilOp(int op) => op is GL.KEEP or GL.ZERO or GL.REPLACE or GL.INCR or GL.INCR_WRAP or GL.DECR or GL.DECR_WRAP or GL.INVERT;

    public void PixelStorei(int pname, int param)
    {
        switch (pname)
        {
            case GL.PACK_ALIGNMENT or GL.UNPACK_ALIGNMENT:
                if (param is not (1 or 2 or 4 or 8))
                {
                    Error(GL.INVALID_VALUE);
                    return;
                }

                if (pname == GL.PACK_ALIGNMENT)
                {
                    Gl.PackAlignment = param;
                }
                else
                {
                    Gl.UnpackAlignment = param;
                }

                return;
            case GL.UNPACK_FLIP_Y_WEBGL:
                Gl.UnpackFlipY = param != 0;
                return;
            case GL.UNPACK_PREMULTIPLY_ALPHA_WEBGL:
                Gl.UnpackPremultiplyAlpha = param != 0;
                return;
            case GL.UNPACK_COLORSPACE_CONVERSION_WEBGL:
                if (param is not (GL.NONE or GL.BROWSER_DEFAULT_WEBGL))
                {
                    Error(GL.INVALID_VALUE);
                    return;
                }

                Gl.UnpackColorspaceConversion = param;
                return;
            default:
                Error(GL.INVALID_ENUM);
                return;
        }
    }

    // Buffers (WebGL 1.0 §5.14.5).
    public WebGLBuffer CreateBuffer() => new(this);

    public void BindBuffer(int target, WebGLBuffer? buffer)
    {
        if (!Live(buffer))
        {
            return;
        }

        if (target is not (GL.ARRAY_BUFFER or GL.ELEMENT_ARRAY_BUFFER))
        {
            Error(GL.INVALID_ENUM);
            return;
        }

        // WebGL 1.0 §6.1: a buffer keeps the first target it is bound to.
        if (buffer is not null)
        {
            if (buffer.Target != 0 && buffer.Target != target)
            {
                Error(GL.INVALID_OPERATION);
                return;
            }

            buffer.Target = target;
        }

        if (target == GL.ARRAY_BUFFER)
        {
            _arrayBuffer = buffer;
        }
        else
        {
            _vertexArray.ElementArrayBuffer = buffer;
        }
    }

    private WebGLBuffer? BoundBuffer(int target)
    {
        switch (target)
        {
            case GL.ARRAY_BUFFER:
                return _arrayBuffer ?? Fail(GL.INVALID_OPERATION);
            case GL.ELEMENT_ARRAY_BUFFER:
                return _vertexArray.ElementArrayBuffer ?? Fail(GL.INVALID_OPERATION);
            default:
                Error(GL.INVALID_ENUM);
                return null;
        }

        WebGLBuffer? Fail(int code)
        {
            Error(code);
            return null;
        }
    }

    /// <summary><c>bufferData</c> with a size: the buffer holds that many zero bytes.</summary>
    public void BufferData(int target, long size, int usage)
    {
        if (size < 0)
        {
            Error(GL.INVALID_VALUE);
            return;
        }

        if (size > int.MaxValue)
        {
            Error(GL.OUT_OF_MEMORY);
            return;
        }

        SetBufferData(target, new byte[size], usage);
    }

    /// <summary><c>bufferData</c> with data, or null for the INVALID_VALUE a null source gives.</summary>
    public void BufferData(int target, ReadOnlySpan<byte> data, bool isNull, int usage)
    {
        if (isNull)
        {
            Error(GL.INVALID_VALUE);
            return;
        }

        SetBufferData(target, data.ToArray(), usage);
    }

    private void SetBufferData(int target, byte[] data, int usage)
    {
        if (target is not (GL.ARRAY_BUFFER or GL.ELEMENT_ARRAY_BUFFER) || usage is not (GL.STREAM_DRAW or GL.STATIC_DRAW or GL.DYNAMIC_DRAW))
        {
            Error(GL.INVALID_ENUM);
            return;
        }

        if (BoundBuffer(target) is not { } buffer)
        {
            return;
        }

        buffer.Data = data;
        buffer.Usage = usage;
    }

    public void BufferSubData(int target, long offset, ReadOnlySpan<byte> data)
    {
        if (target is not (GL.ARRAY_BUFFER or GL.ELEMENT_ARRAY_BUFFER))
        {
            Error(GL.INVALID_ENUM);
            return;
        }

        if (BoundBuffer(target) is not { } buffer)
        {
            return;
        }

        if (offset < 0 || offset + data.Length > buffer.Data.Length)
        {
            Error(GL.INVALID_VALUE);
            return;
        }

        data.CopyTo(buffer.Data.AsSpan((int)offset));
    }

    public object? GetBufferParameter(int target, int pname)
    {
        if (target is not (GL.ARRAY_BUFFER or GL.ELEMENT_ARRAY_BUFFER) || pname is not (GL.BUFFER_SIZE or GL.BUFFER_USAGE))
        {
            Error(GL.INVALID_ENUM);
            return null;
        }

        if (BoundBuffer(target) is not { } buffer)
        {
            return null;
        }

        return pname == GL.BUFFER_SIZE ? buffer.Data.Length : buffer.Usage;
    }

    public void DeleteBuffer(WebGLBuffer? buffer)
    {
        if (!Owns(buffer) || buffer is null || buffer.Deleted)
        {
            return;
        }

        buffer.Deleted = true;
        if (_arrayBuffer == buffer)
        {
            _arrayBuffer = null;
        }

        if (_vertexArray.ElementArrayBuffer == buffer)
        {
            _vertexArray.ElementArrayBuffer = null;
        }

        foreach (var attribute in _vertexArray.Attributes)
        {
            if (attribute.Buffer == buffer)
            {
                attribute.Buffer = null;
            }
        }
    }

    public bool IsBuffer(WebGLBuffer? buffer) => buffer is { Deleted: false, Target: not 0 } && IsCurrent(buffer);

    // Vertex attributes (WebGL 1.0 §5.14.10).
    private bool CheckAttribute(int index)
    {
        if ((uint)index >= GlslLimits.MaxVertexAttribs)
        {
            Error(GL.INVALID_VALUE);
            return false;
        }

        return true;
    }

    public void EnableVertexAttribArray(int index)
    {
        if (CheckAttribute(index))
        {
            _vertexArray.Attributes[index].Enabled = true;
        }
    }

    public void DisableVertexAttribArray(int index)
    {
        if (CheckAttribute(index))
        {
            _vertexArray.Attributes[index].Enabled = false;
        }
    }

    public void VertexAttrib1f(int index, float x) => VertexAttrib(index, [x, 0, 0, 1]);

    public void VertexAttrib2f(int index, float x, float y) => VertexAttrib(index, [x, y, 0, 1]);

    public void VertexAttrib3f(int index, float x, float y, float z) => VertexAttrib(index, [x, y, z, 1]);

    public void VertexAttrib4f(int index, float x, float y, float z, float w) => VertexAttrib(index, [x, y, z, w]);

    /// <summary><c>vertexAttrib{size}fv</c>: the first <paramref name="size"/> values.</summary>
    public void VertexAttribVector(int index, int size, ReadOnlySpan<float> values)
    {
        if (values.Length < size)
        {
            Error(GL.INVALID_VALUE);
            return;
        }

        float[] value = [0, 0, 0, 1];
        values[..size].CopyTo(value);
        VertexAttrib(index, value);
    }

    private void VertexAttrib(int index, float[] value)
    {
        if (CheckAttribute(index))
        {
            _currentAttributes[index] = value;
        }
    }

    public void VertexAttribPointer(int index, int size, int type, bool normalized, int stride, long offset)
    {
        if (!CheckAttribute(index))
        {
            return;
        }

        if (size is < 1 or > 4 || stride is < 0 or > 255 || offset < 0)
        {
            Error(GL.INVALID_VALUE);
            return;
        }

        var bytes = TypeSize(type);
        if (bytes == 0)
        {
            Error(GL.INVALID_ENUM);
            return;
        }

        // WebGL 1.0 §6.3 and §6.4: no buffer means no offset, and the offset
        // and stride must be multiples of the type size.
        if ((_arrayBuffer is null && offset != 0) || offset % bytes != 0 || stride % bytes != 0)
        {
            Error(GL.INVALID_OPERATION);
            return;
        }

        var attribute = _vertexArray.Attributes[index];
        (attribute.Buffer, attribute.Size, attribute.Type, attribute.Normalized, attribute.Stride, attribute.Offset) =
            (_arrayBuffer, size, type, normalized, stride, offset);
    }

    private static int TypeSize(int type) => type switch
    {
        GL.BYTE or GL.UNSIGNED_BYTE => 1,
        GL.SHORT or GL.UNSIGNED_SHORT => 2,
        GL.FLOAT => 4,
        _ => 0,
    };

    public object? GetVertexAttrib(int index, int pname)
    {
        if (!CheckAttribute(index))
        {
            return null;
        }

        var attribute = _vertexArray.Attributes[index];
        switch (pname)
        {
            case GL.VERTEX_ATTRIB_ARRAY_BUFFER_BINDING:
                return attribute.Buffer;
            case GL.VERTEX_ATTRIB_ARRAY_ENABLED:
                return attribute.Enabled;
            case GL.VERTEX_ATTRIB_ARRAY_SIZE:
                return attribute.Size;
            case GL.VERTEX_ATTRIB_ARRAY_STRIDE:
                return attribute.Stride;
            case GL.VERTEX_ATTRIB_ARRAY_TYPE:
                return attribute.Type;
            case GL.VERTEX_ATTRIB_ARRAY_NORMALIZED:
                return attribute.Normalized;
            case GL.CURRENT_VERTEX_ATTRIB:
                return _currentAttributes[index].ToArray();
            case DivisorParameter when _instancedArrays is not null:
                return attribute.Divisor;
            default:
                Error(GL.INVALID_ENUM);
                return null;
        }
    }

    public long GetVertexAttribOffset(int index, int pname)
    {
        if (_lost)
        {
            return 0;
        }

        if (!CheckAttribute(index))
        {
            return 0;
        }

        if (pname != GL.VERTEX_ATTRIB_ARRAY_POINTER)
        {
            Error(GL.INVALID_ENUM);
            return 0;
        }

        return _vertexArray.Attributes[index].Offset;
    }

    /// <summary>The context state that <c>getParameter</c> reads.</summary>
    internal sealed class State
    {
        public HashSet<int> Enabled { get; } = [GL.DITHER];

        public float[] BlendColor { get; set; } = [0, 0, 0, 0];

        public int BlendEquationRgb { get; set; } = GL.FUNC_ADD;

        public int BlendEquationAlpha { get; set; } = GL.FUNC_ADD;

        public int BlendSrcRgb { get; set; } = GL.ONE;

        public int BlendDstRgb { get; set; } = GL.ZERO;

        public int BlendSrcAlpha { get; set; } = GL.ONE;

        public int BlendDstAlpha { get; set; } = GL.ZERO;

        public float[] ClearColor { get; set; } = [0, 0, 0, 0];

        public float ClearDepth { get; set; } = 1;

        public int ClearStencil { get; set; }

        public bool[] ColorMask { get; set; } = [true, true, true, true];

        public int CullFace { get; set; } = GL.BACK;

        public int FrontFace { get; set; } = GL.CCW;

        public int DepthFunc { get; set; } = GL.LESS;

        public bool DepthMask { get; set; } = true;

        public (float Near, float Far) DepthRange { get; set; } = (0, 1);

        public float LineWidth { get; set; } = 1;

        public (float Factor, float Units) PolygonOffset { get; set; }

        public (float Value, bool Invert) SampleCoverage { get; set; } = (1, false);

        public (int X, int Y, int Width, int Height) Scissor { get; set; }

        public (int X, int Y, int Width, int Height) Viewport { get; set; }

        public bool ViewportSet { get; set; }

        public StencilState StencilFront { get; set; } = StencilState.Initial;

        public StencilState StencilBack { get; set; } = StencilState.Initial;

        public int PackAlignment { get; set; } = 4;

        public int UnpackAlignment { get; set; } = 4;

        public bool UnpackFlipY { get; set; }

        public bool UnpackPremultiplyAlpha { get; set; }

        public int UnpackColorspaceConversion { get; set; } = GL.BROWSER_DEFAULT_WEBGL;

        public int MipmapHint { get; set; } = GL.DONT_CARE;

        public int DerivativeHint { get; set; } = GL.DONT_CARE;
    }

    internal sealed record StencilState(int Func, int Ref, int ValueMask, int WriteMask, int Fail, int DepthFail, int Pass)
    {
        public static readonly StencilState Initial = new(GL.ALWAYS, 0, -1, -1, GL.KEEP, GL.KEEP, GL.KEEP);
    }

    /// <summary>The state of one vertex attribute array.</summary>
    internal sealed class WebGLAttribute
    {
        public bool Enabled { get; set; }

        public WebGLBuffer? Buffer { get; set; }

        public int Size { get; set; } = 4;

        public int Type { get; set; } = GL.FLOAT;

        public bool Normalized { get; set; }

        public int Stride { get; set; }

        public long Offset { get; set; }

        /// <summary>ANGLE_instanced_arrays: 0 advances per vertex, n per n instances.</summary>
        public int Divisor { get; set; }
    }
}
