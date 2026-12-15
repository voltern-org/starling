// SPDX-License-Identifier: Apache-2.0
namespace Starling.Html.WebGL;

/// <summary>WebGL 1.0 §5.3 <c>WebGLObject</c>: an object that belongs to one context.</summary>
public abstract class WebGLObject
{
    private protected WebGLObject(WebGLRenderingContext context)
    {
        Context = context;
        ContextGeneration = context.ContextGeneration;
    }

    public string Label { get; set; } = "";

    internal WebGLRenderingContext Context { get; }

    /// <summary>The context's generation when the object was made. A context
    /// loss invalidates the objects of earlier generations (WebGL 1.0 §5.15.2).</summary>
    internal int ContextGeneration { get; }

    /// <summary>True once script called the matching delete function.</summary>
    internal bool Deleted { get; set; }
}

/// <summary>WebGL 1.0 §5.4 <c>WebGLBuffer</c>.</summary>
public sealed class WebGLBuffer : WebGLObject
{
    internal WebGLBuffer(WebGLRenderingContext context)
        : base(context)
    {
    }

    internal byte[] Data { get; set; } = [];

    internal int Usage { get; set; } = GL.STATIC_DRAW;

    /// <summary>ARRAY_BUFFER or ELEMENT_ARRAY_BUFFER after the first bind, 0 before.</summary>
    internal int Target { get; set; }
}

/// <summary>
/// OES_vertex_array_object <c>WebGLVertexArrayObjectOES</c>: the attribute
/// arrays and the element array buffer. The context's default vertex array
/// is one too, which script never sees.
/// </summary>
public sealed class WebGLVertexArrayObjectOES : WebGLObject
{
    internal WebGLVertexArrayObjectOES(WebGLRenderingContext context)
        : base(context)
    {
        for (var i = 0; i < Attributes.Length; i++)
        {
            Attributes[i] = new WebGLRenderingContext.WebGLAttribute();
        }
    }

    internal WebGLRenderingContext.WebGLAttribute[] Attributes { get; } = new WebGLRenderingContext.WebGLAttribute[GlslLimits.MaxVertexAttribs];

    internal WebGLBuffer? ElementArrayBuffer { get; set; }

    /// <summary>True after the first bind, when the object becomes a vertex array.</summary>
    internal bool Bound { get; set; }
}

/// <summary>WebGL 1.0 §5.6 <c>WebGLProgram</c>.</summary>
public sealed class WebGLProgram : WebGLObject
{
    internal WebGLProgram(WebGLRenderingContext context)
        : base(context)
    {
    }

    internal WebGLShader? VertexShader { get; set; }

    internal WebGLShader? FragmentShader { get; set; }

    internal Dictionary<string, int> AttributeBindings { get; } = new(StringComparer.Ordinal);

    internal bool LinkStatus { get; set; }

    internal bool ValidateStatus { get; set; }

    internal string InfoLog { get; set; } = "";

    /// <summary>The executable of the last successful link.</summary>
    internal GlslProgram? Linked { get; set; }

    /// <summary>Advances at each link, so older uniform locations stop working.</summary>
    internal int Generation { get; set; }
}

/// <summary>WebGL 1.0 §5.8 <c>WebGLShader</c>.</summary>
public sealed class WebGLShader : WebGLObject
{
    internal WebGLShader(WebGLRenderingContext context, int type)
        : base(context)
    {
        Type = type;
    }

    internal int Type { get; }

    internal string Source { get; set; } = "";

    internal bool CompileStatus { get; set; }

    internal string InfoLog { get; set; } = "";

    internal GlslShader? Compiled { get; set; }

    /// <summary>Programs the shader is attached to. A deleted shader lives
    /// until it is detached from all of them.</summary>
    internal int Attachments { get; set; }
}

/// <summary>WebGL 1.0 §5.9 <c>WebGLTexture</c>.</summary>
public sealed class WebGLTexture : WebGLObject
{
    internal WebGLTexture(WebGLRenderingContext context)
        : base(context)
    {
    }

    /// <summary>TEXTURE_2D or TEXTURE_CUBE_MAP after the first bind, 0 before.</summary>
    internal int Target { get; set; }

    /// <summary>Images by face, then by level. One face for TEXTURE_2D, six for a cube map.</summary>
    internal WebGLImage?[][] Faces { get; set; } = [];

    internal int MinFilter { get; set; } = GL.NEAREST_MIPMAP_LINEAR;

    internal int MagFilter { get; set; } = GL.LINEAR;

    internal int WrapS { get; set; } = GL.REPEAT;

    internal int WrapT { get; set; } = GL.REPEAT;

    /// <summary>EXT_texture_filter_anisotropic TEXTURE_MAX_ANISOTROPY_EXT, at least 1.</summary>
    internal float MaxAnisotropy { get; set; } = 1;
}

/// <summary>WebGL 1.0 §5.7 <c>WebGLRenderbuffer</c>.</summary>
public sealed class WebGLRenderbuffer : WebGLObject
{
    internal WebGLRenderbuffer(WebGLRenderingContext context)
        : base(context)
    {
    }

    internal bool EverBound { get; set; }

    internal int InternalFormat { get; set; } = GL.RGBA4;

    internal WebGLImage? Image { get; set; }
}

/// <summary>WebGL 1.0 §5.5 <c>WebGLFramebuffer</c>.</summary>
public sealed class WebGLFramebuffer : WebGLObject
{
    internal WebGLFramebuffer(WebGLRenderingContext context)
        : base(context)
    {
    }

    internal bool EverBound { get; set; }

    /// <summary>Attachments by attachment point: COLOR_ATTACHMENT0,
    /// DEPTH_ATTACHMENT, STENCIL_ATTACHMENT or DEPTH_STENCIL_ATTACHMENT.</summary>
    internal Dictionary<int, WebGLAttachment> Attachments { get; } = [];

    /// <summary>WEBGL_draw_buffers DRAW_BUFFERi_WEBGL: COLOR_ATTACHMENTi or NONE.</summary>
    internal int[] DrawBuffers { get; set; } = [GL.COLOR_ATTACHMENT0, GL.NONE, GL.NONE, GL.NONE];
}

/// <summary>An image attached to a framebuffer: a renderbuffer, or one level
/// of one face of a texture.</summary>
internal abstract record WebGLAttachment
{
    private WebGLAttachment()
    {
    }

    public abstract WebGLObject Object { get; }

    public abstract WebGLImage? Image { get; }

    public sealed record Renderbuffer(WebGLRenderbuffer Buffer) : WebGLAttachment
    {
        public override WebGLObject Object => Buffer;

        public override WebGLImage? Image => Buffer.Image;
    }

    public sealed record Texture(WebGLTexture Tex, int Face, int Level) : WebGLAttachment
    {
        public override WebGLObject Object => Tex;

        public override WebGLImage? Image => Face < Tex.Faces.Length && Level < Tex.Faces[Face].Length ? Tex.Faces[Face][Level] : null;
    }
}

/// <summary>WebGL 1.0 §5.10 <c>WebGLUniformLocation</c>.</summary>
public sealed class WebGLUniformLocation
{
    internal WebGLUniformLocation(WebGLProgram program, int generation, GlslUniform uniform, int arrayIndex)
    {
        Program = program;
        Generation = generation;
        Uniform = uniform;
        ArrayIndex = arrayIndex;
    }

    internal WebGLProgram Program { get; }

    internal int Generation { get; }

    internal GlslUniform Uniform { get; }

    internal int ArrayIndex { get; }
}

/// <summary>WebGL 1.0 §5.11 <c>WebGLActiveInfo</c>.</summary>
public sealed class WebGLActiveInfo(int size, int type, string name)
{
    public int Size { get; } = size;

    public int Type { get; } = type;

    public string Name { get; } = name;
}

/// <summary>WebGL 1.0 §5.12 <c>WebGLShaderPrecisionFormat</c>.</summary>
public sealed class WebGLShaderPrecisionFormat(int rangeMin, int rangeMax, int precision)
{
    public int RangeMin { get; } = rangeMin;

    public int RangeMax { get; } = rangeMax;

    public int Precision { get; } = precision;
}

/// <summary>The WebGL context creation attributes (WebGL 1.0 §5.2).</summary>
public sealed record WebGLContextAttributes
{
    public static readonly WebGLContextAttributes Default = new();

    public bool Alpha { get; init; } = true;

    public bool Depth { get; init; } = true;

    public bool Stencil { get; init; }

    public bool Antialias { get; init; } = true;

    public bool PremultipliedAlpha { get; init; } = true;

    public bool PreserveDrawingBuffer { get; init; }

    public string PowerPreference { get; init; } = "default";

    public bool FailIfMajorPerformanceCaveat { get; init; }

    public bool Desynchronized { get; init; }
}
