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
        arrayObject is { Deleted: false, Bound: true } && ReferenceEquals(arrayObject.Context, _context);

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

public sealed partial class WebGLRenderingContext
{
    // OES_standard_derivatives and EXT_blend_minmax enum values.
    private const int FragmentShaderDerivativeHint = 0x8B8B;
    private const int BlendMin = 0x8007;
    private const int BlendMax = 0x8008;
    private const int VertexArrayBinding = 0x85B5;
    private const int DivisorParameter = 0x88FE;

    private static readonly string[] SupportedExtensions =
    [
        "ANGLE_instanced_arrays",
        "EXT_blend_minmax",
        "OES_element_index_uint",
        "OES_standard_derivatives",
        "OES_vertex_array_object",
    ];

    private readonly HashSet<string> _shaderExtensions = new(StringComparer.Ordinal);
    private OesStandardDerivatives? _standardDerivatives;
    private ExtBlendMinmax? _blendMinmax;
    private OesElementIndexUint? _elementIndexUint;
    private OesVertexArrayObject? _vertexArrayObject;
    private AngleInstancedArrays? _instancedArrays;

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

        return null;
    }

    internal void BindVertexArray(WebGLVertexArrayObjectOES? arrayObject)
    {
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

    internal void VertexAttribDivisor(int index, int divisor)
    {
        if (CheckAttribute(index))
        {
            // A GLuint divisor past int range never advances within an int instance count.
            _vertexArray.Attributes[index].Divisor = (int)Math.Min((uint)divisor, int.MaxValue);
        }
    }
}
