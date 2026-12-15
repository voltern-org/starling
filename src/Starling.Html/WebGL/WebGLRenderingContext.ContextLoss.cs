// SPDX-License-Identifier: Apache-2.0
using Starling.Dom.Events;
using Starling.Html.Canvas;

namespace Starling.Html.WebGL;

/// <summary>The <c>WEBGL_lose_context</c> extension object. It stays enabled
/// while the context is lost.</summary>
public sealed class WebglLoseContext
{
    private readonly WebGLRenderingContext _context;

    internal WebglLoseContext(WebGLRenderingContext context)
    {
        _context = context;
    }

    public void LoseContext() => _context.LoseContext();

    public void RestoreContext() => _context.RestoreContext();
}

/// <summary>WebGL 1.0 §5.15 <c>WebGLContextEvent</c>.</summary>
public sealed class WebGLContextEvent(string type, EventInit init) : Event(type, init)
{
    public string StatusMessage { get; init; } = "";
}

public sealed partial class WebGLRenderingContext
{
    private const int ContextLostWebGL = 0x9242;

    private WebglLoseContext? _loseContext;
    private bool _lost;
    private bool _restorable;

    /// <summary>Queues a task on the event loop of the window or worker that
    /// made the context. The host sets it. Without it, the context lost and
    /// restored events never fire, so a lost context stays lost.</summary>
    public Action<Action>? QueueTask { get; set; }

    /// <summary>Advances when the context is lost and when it is restored.
    /// Objects of an earlier generation are invalid.</summary>
    internal int ContextGeneration { get; private set; }

    /// <summary>WebGL 1.0 §5.14.13: the webgl context lost flag.</summary>
    public bool IsContextLost() => _lost;

    // The canvas element or OffscreenCanvas that context events target.
    private EventTarget Canvas => (EventTarget?)Element ?? Offscreen!;

    // WEBGL_lose_context loseContext: the WebGL 1.0 §5.15.2 steps to lose the
    // context, with the lost event queued as a task.
    internal void LoseContext()
    {
        if (_lost)
        {
            Error(GL.INVALID_OPERATION);
            return;
        }

        _lost = true;
        _restorable = false;
        ContextGeneration++;
        ResetState();
        _drawingBuffer?.Release();
        _drawingBuffer = null;
        _presented?.Release();
        _presented = null;
        _drawnSincePresent = false;
        Changed();
        // WebGL 1.0 §5.14.13: getError reports the loss once.
        _error = ContextLostWebGL;
        QueueTask?.Invoke(() =>
        {
            var lost = new WebGLContextEvent("webglcontextlost", new EventInit(Cancelable: true)) { IsTrusted = true };
            Canvas.DispatchEvent(lost);
            // Only a canceled lost event makes the context restorable.
            _restorable = _lost && lost.DefaultPrevented;
        });
    }

    // WEBGL_lose_context restoreContext: queues the WebGL 1.0 §5.15.3 steps
    // to restore the context. It stays lost until that task runs.
    internal void RestoreContext()
    {
        if (!_lost || !_restorable || QueueTask is not { } queue)
        {
            Error(GL.INVALID_OPERATION);
            return;
        }

        _restorable = false;
        queue(() =>
        {
            var (width, height) = Element is { } element ? CanvasRenderingContext2D.SizeOf(element) : Offscreen!.Size;
            if (!_lost || !AllocateDrawingBuffer(width, height, InitialDrawingBufferFormat))
            {
                return;
            }

            // Objects made while the context was lost stay invalid.
            ContextGeneration++;
            _lost = false;
            _error = GL.NO_ERROR;
            Canvas.DispatchEvent(new WebGLContextEvent("webglcontextrestored", default) { IsTrusted = true });
        });
    }

    // The initial state of every GL setting, binding and extension, except
    // WEBGL_lose_context, which stays enabled.
    private void ResetState()
    {
        Gl = new State();
        Array.Clear(_textures2D);
        Array.Clear(_texturesCube);
        foreach (var attribute in _currentAttributes)
        {
            (attribute[0], attribute[1], attribute[2], attribute[3]) = (0, 0, 0, 1);
        }

        _vertexArray = _defaultVertexArray = new WebGLVertexArrayObjectOES(this);
        (_arrayBuffer, _framebuffer, _renderbuffer, _program, _activeTexture) = (null, null, null, null, 0);
        _shaderExtensions.Clear();
        (_standardDerivatives, _blendMinmax, _elementIndexUint, _vertexArrayObject, _instancedArrays) = (null, null, null, null, null);
        (_textureFloat, _textureFloatLinear, _colorBufferFloat, _floatBlend) = (null, null, null, null);
        (_textureHalfFloat, _textureHalfFloatLinear, _colorBufferHalfFloat, _depthTexture) = (null, null, null, null);
        (_anisotropic, _shaderTextureLod, _fragDepth, _srgb) = (null, null, null, null);
        (_s3tc, _s3tcSrgb, _parallelShaderCompile, _drawBuffers) = (null, null, null, null);
        _defaultDrawBuffer = GL.BACK;
    }
}
