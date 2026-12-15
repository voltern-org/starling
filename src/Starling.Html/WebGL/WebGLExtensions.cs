// SPDX-License-Identifier: Apache-2.0
namespace Starling.Html.WebGL;

/// <summary>The <c>OES_standard_derivatives</c> extension object.</summary>
public sealed class OesStandardDerivatives;

/// <summary>The <c>EXT_blend_minmax</c> extension object.</summary>
public sealed class ExtBlendMinmax;

/// <summary>The <c>OES_element_index_uint</c> extension object.</summary>
public sealed class OesElementIndexUint;

/// <summary>The <c>OES_vertex_array_object</c> extension object.</summary>
public sealed class OesVertexArrayObject
{
    private readonly WebGLRenderingContext _context;

    internal OesVertexArrayObject(WebGLRenderingContext context)
    {
        _context = context;
    }

    public WebGLVertexArrayObjectOES CreateVertexArrayOES() => new(_context);

    public void DeleteVertexArrayOES(WebGLVertexArrayObjectOES? arrayObject) => _context.DeleteVertexArray(arrayObject);

    public bool IsVertexArrayOES(WebGLVertexArrayObjectOES? arrayObject) =>
        arrayObject is { Deleted: false, Bound: true } && _context.IsCurrent(arrayObject);

    public void BindVertexArrayOES(WebGLVertexArrayObjectOES? arrayObject) => _context.BindVertexArray(arrayObject);
}

/// <summary>The <c>ANGLE_instanced_arrays</c> extension object.</summary>
public sealed class AngleInstancedArrays
{
    private readonly WebGLRenderingContext _context;

    internal AngleInstancedArrays(WebGLRenderingContext context)
    {
        _context = context;
    }

    public void DrawArraysInstancedANGLE(int mode, int first, int count, int primcount) =>
        _context.DrawArrays(mode, first, count, primcount, instanced: true);

    public void DrawElementsInstancedANGLE(int mode, int count, int type, long offset, int primcount) =>
        _context.DrawElements(mode, count, type, offset, primcount, instanced: true);

    public void VertexAttribDivisorANGLE(int index, int divisor) => _context.VertexAttribDivisor(index, divisor);
}

/// <summary>The <c>OES_texture_float</c> extension object.</summary>
public sealed class OesTextureFloat;

/// <summary>The <c>OES_texture_float_linear</c> extension object.</summary>
public sealed class OesTextureFloatLinear;

/// <summary>The <c>WEBGL_color_buffer_float</c> extension object.</summary>
public sealed class WebglColorBufferFloat;

/// <summary>The <c>EXT_float_blend</c> extension object.</summary>
public sealed class ExtFloatBlend;

/// <summary>The <c>OES_texture_half_float</c> extension object.</summary>
public sealed class OesTextureHalfFloat;

/// <summary>The <c>OES_texture_half_float_linear</c> extension object.</summary>
public sealed class OesTextureHalfFloatLinear;

/// <summary>The <c>EXT_color_buffer_half_float</c> extension object.</summary>
public sealed class ExtColorBufferHalfFloat;

/// <summary>The <c>WEBGL_depth_texture</c> extension object.</summary>
public sealed class WebglDepthTexture;

/// <summary>The <c>EXT_texture_filter_anisotropic</c> extension object.</summary>
public sealed class ExtTextureFilterAnisotropic;

/// <summary>The <c>EXT_shader_texture_lod</c> extension object.</summary>
public sealed class ExtShaderTextureLod;

/// <summary>The <c>EXT_frag_depth</c> extension object.</summary>
public sealed class ExtFragDepth;

/// <summary>The <c>EXT_sRGB</c> extension object.</summary>
public sealed class ExtSrgb;

/// <summary>The <c>WEBGL_compressed_texture_s3tc</c> extension object.</summary>
public sealed class WebglCompressedTextureS3tc;

/// <summary>The <c>WEBGL_compressed_texture_s3tc_srgb</c> extension object.</summary>
public sealed class WebglCompressedTextureS3tcSrgb;

/// <summary>The <c>KHR_parallel_shader_compile</c> extension object.</summary>
public sealed class KhrParallelShaderCompile;

/// <summary>The <c>WEBGL_draw_buffers</c> extension object.</summary>
public sealed class WebglDrawBuffers
{
    private readonly WebGLRenderingContext _context;

    internal WebglDrawBuffers(WebGLRenderingContext context)
    {
        _context = context;
    }

    public void DrawBuffersWEBGL(IReadOnlyList<int> buffers) => _context.DrawBuffers(buffers);
}

/// <summary>The enum values of the WebGL 1.0 extensions that other files use.</summary>
internal static class GLExt
{
    public const int HALF_FLOAT_OES = 0x8D61;
    public const int RGBA32F_EXT = 0x8814;
    public const int RGBA16F_EXT = 0x881A;
    public const int RGB16F_EXT = 0x881B;
    public const int FRAMEBUFFER_ATTACHMENT_COMPONENT_TYPE_EXT = 0x8211;
    public const int UNSIGNED_NORMALIZED_EXT = 0x8C17;
    public const int UNSIGNED_INT_24_8_WEBGL = 0x84FA;
    public const int TEXTURE_MAX_ANISOTROPY_EXT = 0x84FE;
    public const int MAX_TEXTURE_MAX_ANISOTROPY_EXT = 0x84FF;
    public const int MAX_DRAW_BUFFERS_WEBGL = 0x8824;
    public const int SRGB_EXT = 0x8C40;
    public const int SRGB_ALPHA_EXT = 0x8C42;
    public const int SRGB8_ALPHA8_EXT = 0x8C43;
    public const int FRAMEBUFFER_ATTACHMENT_COLOR_ENCODING_EXT = 0x8210;
    public const int DRAW_BUFFER0_WEBGL = 0x8825;
    public const int MAX_COLOR_ATTACHMENTS_WEBGL = 0x8CDF;
    public const int COMPLETION_STATUS_KHR = 0x91B1;
    public const int RGBA8 = 0x8058;
    public const int RGB8 = 0x8051;
}

public sealed partial class WebGLRenderingContext
{
    // OES_standard_derivatives and EXT_blend_minmax enum values.
    private const int FragmentShaderDerivativeHint = 0x8B8B;
    private const int BlendMin = 0x8007;
    private const int BlendMax = 0x8008;
    private const int VertexArrayBinding = 0x85B5;
    private const int DivisorParameter = 0x88FE;

    // EXT_texture_filter_anisotropic: the most samples one lookup takes.
    private const float MaxAnisotropy = 16;

    private static readonly string[] SupportedExtensions =
    [
        "ANGLE_instanced_arrays",
        "EXT_blend_minmax",
        "EXT_color_buffer_half_float",
        "EXT_float_blend",
        "EXT_frag_depth",
        "EXT_sRGB",
        "EXT_shader_texture_lod",
        "EXT_texture_filter_anisotropic",
        "KHR_parallel_shader_compile",
        "OES_element_index_uint",
        "OES_standard_derivatives",
        "OES_texture_float",
        "OES_texture_float_linear",
        "OES_texture_half_float",
        "OES_texture_half_float_linear",
        "OES_vertex_array_object",
        "WEBGL_color_buffer_float",
        "WEBGL_compressed_texture_s3tc",
        "WEBGL_compressed_texture_s3tc_srgb",
        "WEBGL_depth_texture",
        "WEBGL_draw_buffers",
        "WEBGL_lose_context",
    ];

    private readonly HashSet<string> _shaderExtensions = new(StringComparer.Ordinal);
    private OesStandardDerivatives? _standardDerivatives;
    private ExtBlendMinmax? _blendMinmax;
    private OesElementIndexUint? _elementIndexUint;
    private OesVertexArrayObject? _vertexArrayObject;
    private AngleInstancedArrays? _instancedArrays;
    private OesTextureFloat? _textureFloat;
    private OesTextureFloatLinear? _textureFloatLinear;
    private WebglColorBufferFloat? _colorBufferFloat;
    private ExtFloatBlend? _floatBlend;
    private OesTextureHalfFloat? _textureHalfFloat;
    private OesTextureHalfFloatLinear? _textureHalfFloatLinear;
    private ExtColorBufferHalfFloat? _colorBufferHalfFloat;
    private WebglDepthTexture? _depthTexture;
    private ExtTextureFilterAnisotropic? _anisotropic;
    private ExtShaderTextureLod? _shaderTextureLod;
    private ExtFragDepth? _fragDepth;
    private ExtSrgb? _srgb;
    private WebglCompressedTextureS3tc? _s3tc;
    private WebglCompressedTextureS3tcSrgb? _s3tcSrgb;
    private KhrParallelShaderCompile? _parallelShaderCompile;
    private WebglDrawBuffers? _drawBuffers;

    // WEBGL_draw_buffers: the default framebuffer's draw buffer, BACK or NONE.
    private int _defaultDrawBuffer = GL.BACK;

    // WEBGL_color_buffer_float and EXT_color_buffer_half_float: clearColor and
    // blendColor keep values outside [0, 1]; fixed-point buffers clamp at use.
    private bool UnclampedColors => _colorBufferFloat is not null || _colorBufferHalfFloat is not null;

    public IReadOnlyList<string> GetSupportedExtensions() => SupportedExtensions;

    /// <summary>
    /// Enables an extension and gives its object, the same object for each
    /// call, or null for an unknown name. Names match without regard to ASCII
    /// case (WebGL 1.0 §5.14.14).
    /// </summary>
    public object? GetExtension(string name)
    {
        if (name.Equals("OES_standard_derivatives", StringComparison.OrdinalIgnoreCase))
        {
            _shaderExtensions.Add("GL_OES_standard_derivatives");
            return _standardDerivatives ??= new OesStandardDerivatives();
        }

        if (name.Equals("EXT_blend_minmax", StringComparison.OrdinalIgnoreCase))
        {
            return _blendMinmax ??= new ExtBlendMinmax();
        }

        if (name.Equals("OES_element_index_uint", StringComparison.OrdinalIgnoreCase))
        {
            return _elementIndexUint ??= new OesElementIndexUint();
        }

        if (name.Equals("OES_vertex_array_object", StringComparison.OrdinalIgnoreCase))
        {
            return _vertexArrayObject ??= new OesVertexArrayObject(this);
        }

        if (name.Equals("ANGLE_instanced_arrays", StringComparison.OrdinalIgnoreCase))
        {
            return _instancedArrays ??= new AngleInstancedArrays(this);
        }

        // OES_texture_float enables WEBGL_color_buffer_float and EXT_float_blend
        // with it, and OES_texture_half_float enables EXT_color_buffer_half_float.
        if (name.Equals("OES_texture_float", StringComparison.OrdinalIgnoreCase))
        {
            _colorBufferFloat ??= new WebglColorBufferFloat();
            _floatBlend ??= new ExtFloatBlend();
            return _textureFloat ??= new OesTextureFloat();
        }

        if (name.Equals("OES_texture_half_float", StringComparison.OrdinalIgnoreCase))
        {
            _colorBufferHalfFloat ??= new ExtColorBufferHalfFloat();
            return _textureHalfFloat ??= new OesTextureHalfFloat();
        }

        if (name.Equals("OES_texture_half_float_linear", StringComparison.OrdinalIgnoreCase))
        {
            return _textureHalfFloatLinear ??= new OesTextureHalfFloatLinear();
        }

        if (name.Equals("WEBGL_color_buffer_float", StringComparison.OrdinalIgnoreCase))
        {
            return _colorBufferFloat ??= new WebglColorBufferFloat();
        }

        if (name.Equals("EXT_float_blend", StringComparison.OrdinalIgnoreCase))
        {
            return _floatBlend ??= new ExtFloatBlend();
        }

        if (name.Equals("EXT_color_buffer_half_float", StringComparison.OrdinalIgnoreCase))
        {
            return _colorBufferHalfFloat ??= new ExtColorBufferHalfFloat();
        }

        if (name.Equals("OES_texture_float_linear", StringComparison.OrdinalIgnoreCase))
        {
            return _textureFloatLinear ??= new OesTextureFloatLinear();
        }

        if (name.Equals("WEBGL_depth_texture", StringComparison.OrdinalIgnoreCase))
        {
            return _depthTexture ??= new WebglDepthTexture();
        }

        if (name.Equals("EXT_texture_filter_anisotropic", StringComparison.OrdinalIgnoreCase))
        {
            return _anisotropic ??= new ExtTextureFilterAnisotropic();
        }

        if (name.Equals("EXT_shader_texture_lod", StringComparison.OrdinalIgnoreCase))
        {
            _shaderExtensions.Add("GL_EXT_shader_texture_lod");
            return _shaderTextureLod ??= new ExtShaderTextureLod();
        }

        if (name.Equals("EXT_frag_depth", StringComparison.OrdinalIgnoreCase))
        {
            _shaderExtensions.Add("GL_EXT_frag_depth");
            return _fragDepth ??= new ExtFragDepth();
        }

        if (name.Equals("EXT_sRGB", StringComparison.OrdinalIgnoreCase))
        {
            return _srgb ??= new ExtSrgb();
        }

        if (name.Equals("WEBGL_compressed_texture_s3tc", StringComparison.OrdinalIgnoreCase))
        {
            return _s3tc ??= new WebglCompressedTextureS3tc();
        }

        if (name.Equals("WEBGL_compressed_texture_s3tc_srgb", StringComparison.OrdinalIgnoreCase))
        {
            return _s3tcSrgb ??= new WebglCompressedTextureS3tcSrgb();
        }

        if (name.Equals("KHR_parallel_shader_compile", StringComparison.OrdinalIgnoreCase))
        {
            return _parallelShaderCompile ??= new KhrParallelShaderCompile();
        }

        if (name.Equals("WEBGL_lose_context", StringComparison.OrdinalIgnoreCase))
        {
            return _loseContext ??= new WebglLoseContext(this);
        }

        if (name.Equals("WEBGL_draw_buffers", StringComparison.OrdinalIgnoreCase))
        {
            _shaderExtensions.Add("GL_EXT_draw_buffers");
            return _drawBuffers ??= new WebglDrawBuffers(this);
        }

        return null;
    }

    internal void BindVertexArray(WebGLVertexArrayObjectOES? arrayObject)
    {
        // An extension function does nothing while the context is lost.
        if (_lost)
        {
            return;
        }

        if (!Live(arrayObject))
        {
            return;
        }

        _vertexArray = arrayObject ?? _defaultVertexArray;
        _vertexArray.Bound = true;
    }

    // Deleting the bound vertex array binds the default one.
    internal void DeleteVertexArray(WebGLVertexArrayObjectOES? arrayObject)
    {
        // An extension function does nothing while the context is lost.
        if (_lost)
        {
            return;
        }

        if (!Owns(arrayObject) || arrayObject is null || arrayObject.Deleted)
        {
            return;
        }

        arrayObject.Deleted = true;
        if (_vertexArray == arrayObject)
        {
            _vertexArray = _defaultVertexArray;
        }
    }

    // EXT_draw_buffers: the default framebuffer takes one buffer, BACK or
    // NONE; a framebuffer object takes COLOR_ATTACHMENTi or NONE at index i.
    internal void DrawBuffers(IReadOnlyList<int> buffers)
    {
        // An extension function does nothing while the context is lost.
        if (_lost)
        {
            return;
        }

        if (_framebuffer is null)
        {
            if (buffers.Count != 1 || buffers[0] is not (GL.BACK or GL.NONE))
            {
                Error(GL.INVALID_OPERATION);
                return;
            }

            _defaultDrawBuffer = buffers[0];
            return;
        }

        if (buffers.Count > GlslLimits.MaxDrawBuffersWebGL)
        {
            Error(GL.INVALID_VALUE);
            return;
        }

        var state = new int[GlslLimits.MaxDrawBuffersWebGL];
        for (var i = 0; i < buffers.Count; i++)
        {
            if (buffers[i] != GL.NONE && buffers[i] != GL.COLOR_ATTACHMENT0 + i)
            {
                Error(GL.INVALID_OPERATION);
                return;
            }

            state[i] = buffers[i];
        }

        _framebuffer.DrawBuffers = state;
    }

    private int DrawBuffer(int index) => _framebuffer is null ? (index == 0 ? _defaultDrawBuffer : GL.NONE) : _framebuffer.DrawBuffers[index];

    internal void VertexAttribDivisor(int index, int divisor)
    {
        // An extension function does nothing while the context is lost.
        if (_lost)
        {
            return;
        }

        if (CheckAttribute(index))
        {
            // A GLuint divisor past int range never advances within an int instance count.
            _vertexArray.Attributes[index].Divisor = (int)Math.Min((uint)divisor, int.MaxValue);
        }
    }
}
