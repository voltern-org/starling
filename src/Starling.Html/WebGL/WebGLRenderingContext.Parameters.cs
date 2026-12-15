// SPDX-License-Identifier: Apache-2.0
namespace Starling.Html.WebGL;

public sealed partial class WebGLRenderingContext
{
    /// <summary>
    /// WebGL 1.0 §5.14.3 <c>getParameter</c>. The value is a bool, an int, a
    /// double, a string, a WebGL object, null, or an array: <c>float[]</c> for a
    /// <c>Float32Array</c>, <c>int[]</c> for an <c>Int32Array</c>, <c>uint[]</c>
    /// for a <c>Uint32Array</c> and <c>bool[]</c> for a sequence of booleans.
    /// </summary>
    public object? GetParameter(int pname)
    {
        var gl = Gl;
        var (colorBits, alphaBits, depthBits, stencilBits) = TargetBits();
        switch (pname)
        {
            case GL.ACTIVE_TEXTURE:
                return GL.TEXTURE0 + _activeTexture;
            case GL.ALIASED_LINE_WIDTH_RANGE:
                return new float[] { 1, 1 };
            case GL.ALIASED_POINT_SIZE_RANGE:
                return new float[] { 1, MaxPointSize };
            case GL.RED_BITS or GL.GREEN_BITS or GL.BLUE_BITS:
                return colorBits;
            case GL.ALPHA_BITS:
                return alphaBits;
            case GL.DEPTH_BITS:
                return depthBits;
            case GL.STENCIL_BITS:
                return stencilBits;
            case GL.SUBPIXEL_BITS:
                return 4;
            case GL.ARRAY_BUFFER_BINDING:
                return _arrayBuffer;
            case GL.ELEMENT_ARRAY_BUFFER_BINDING:
                return _vertexArray.ElementArrayBuffer;
            case GL.FRAMEBUFFER_BINDING:
                return _framebuffer;
            case GL.RENDERBUFFER_BINDING:
                return _renderbuffer;
            case GL.CURRENT_PROGRAM:
                return _program;
            case GL.TEXTURE_BINDING_2D:
                return _textures2D[_activeTexture];
            case GL.TEXTURE_BINDING_CUBE_MAP:
                return _texturesCube[_activeTexture];
            case GL.BLEND or GL.CULL_FACE or GL.DEPTH_TEST or GL.DITHER or GL.POLYGON_OFFSET_FILL or GL.SAMPLE_ALPHA_TO_COVERAGE
                or GL.SAMPLE_COVERAGE or GL.SCISSOR_TEST or GL.STENCIL_TEST:
                return gl.Enabled.Contains(pname);
            case GL.BLEND_COLOR:
                return gl.BlendColor.ToArray();
            case GL.BLEND_EQUATION_RGB:
                return gl.BlendEquationRgb;
            case GL.BLEND_EQUATION_ALPHA:
                return gl.BlendEquationAlpha;
            case GL.BLEND_SRC_RGB:
                return gl.BlendSrcRgb;
            case GL.BLEND_DST_RGB:
                return gl.BlendDstRgb;
            case GL.BLEND_SRC_ALPHA:
                return gl.BlendSrcAlpha;
            case GL.BLEND_DST_ALPHA:
                return gl.BlendDstAlpha;
            case GL.COLOR_CLEAR_VALUE:
                return gl.ClearColor.ToArray();
            case GL.COLOR_WRITEMASK:
                return gl.ColorMask.ToArray();
            case GL.DEPTH_CLEAR_VALUE:
                return (double)gl.ClearDepth;
            case GL.STENCIL_CLEAR_VALUE:
                return gl.ClearStencil;
            case GL.CULL_FACE_MODE:
                return gl.CullFace;
            case GL.FRONT_FACE:
                return gl.FrontFace;
            case GL.DEPTH_FUNC:
                return gl.DepthFunc;
            case GL.DEPTH_WRITEMASK:
                return gl.DepthMask;
            case GL.DEPTH_RANGE:
                return new[] { gl.DepthRange.Near, gl.DepthRange.Far };
            case GL.LINE_WIDTH:
                return (double)gl.LineWidth;
            case GL.POLYGON_OFFSET_FACTOR:
                return (double)gl.PolygonOffset.Factor;
            case GL.POLYGON_OFFSET_UNITS:
                return (double)gl.PolygonOffset.Units;
            case GL.SAMPLE_COVERAGE_VALUE:
                return (double)gl.SampleCoverage.Value;
            case GL.SAMPLE_COVERAGE_INVERT:
                return gl.SampleCoverage.Invert;
            case GL.SAMPLE_BUFFERS or GL.SAMPLES:
                return 0;
            case GL.SCISSOR_BOX:
                return new[] { gl.Scissor.X, gl.Scissor.Y, gl.Scissor.Width, gl.Scissor.Height };
            case GL.VIEWPORT:
                return new[] { gl.Viewport.X, gl.Viewport.Y, gl.Viewport.Width, gl.Viewport.Height };
            case GL.STENCIL_FUNC:
                return gl.StencilFront.Func;
            case GL.STENCIL_REF:
                return gl.StencilFront.Ref;
            case GL.STENCIL_VALUE_MASK:
                return gl.StencilFront.ValueMask & 255;
            case GL.STENCIL_WRITEMASK:
                return gl.StencilFront.WriteMask & 255;
            case GL.STENCIL_FAIL:
                return gl.StencilFront.Fail;
            case GL.STENCIL_PASS_DEPTH_FAIL:
                return gl.StencilFront.DepthFail;
            case GL.STENCIL_PASS_DEPTH_PASS:
                return gl.StencilFront.Pass;
            case GL.STENCIL_BACK_FUNC:
                return gl.StencilBack.Func;
            case GL.STENCIL_BACK_REF:
                return gl.StencilBack.Ref;
            case GL.STENCIL_BACK_VALUE_MASK:
                return gl.StencilBack.ValueMask & 255;
            case GL.STENCIL_BACK_WRITEMASK:
                return gl.StencilBack.WriteMask & 255;
            case GL.STENCIL_BACK_FAIL:
                return gl.StencilBack.Fail;
            case GL.STENCIL_BACK_PASS_DEPTH_FAIL:
                return gl.StencilBack.DepthFail;
            case GL.STENCIL_BACK_PASS_DEPTH_PASS:
                return gl.StencilBack.Pass;
            case GL.GENERATE_MIPMAP_HINT:
                return gl.MipmapHint;
            case VertexArrayBinding when _vertexArrayObject is not null:
                return _vertexArray == _defaultVertexArray ? null : _vertexArray;
            case GLExt.MAX_DRAW_BUFFERS_WEBGL or GLExt.MAX_COLOR_ATTACHMENTS_WEBGL when _drawBuffers is not null:
                return GlslLimits.MaxDrawBuffersWebGL;
            case >= GLExt.DRAW_BUFFER0_WEBGL and < GLExt.DRAW_BUFFER0_WEBGL + GlslLimits.MaxDrawBuffersWebGL when _drawBuffers is not null:
                return DrawBuffer(pname - GLExt.DRAW_BUFFER0_WEBGL);
            case GLExt.MAX_TEXTURE_MAX_ANISOTROPY_EXT when _anisotropic is not null:
                return (double)MaxAnisotropy;
            case FragmentShaderDerivativeHint when _standardDerivatives is not null:
                return gl.DerivativeHint;
            case GL.PACK_ALIGNMENT:
                return gl.PackAlignment;
            case GL.UNPACK_ALIGNMENT:
                return gl.UnpackAlignment;
            case GL.UNPACK_FLIP_Y_WEBGL:
                return gl.UnpackFlipY;
            case GL.UNPACK_PREMULTIPLY_ALPHA_WEBGL:
                return gl.UnpackPremultiplyAlpha;
            case GL.UNPACK_COLORSPACE_CONVERSION_WEBGL:
                return gl.UnpackColorspaceConversion;
            case GL.MAX_TEXTURE_SIZE or GL.MAX_CUBE_MAP_TEXTURE_SIZE or GL.MAX_RENDERBUFFER_SIZE:
                return MaxSize;
            case GL.MAX_VIEWPORT_DIMS:
                return new[] { MaxSize, MaxSize };
            case GL.MAX_VERTEX_ATTRIBS:
                return GlslLimits.MaxVertexAttribs;
            case GL.MAX_VERTEX_UNIFORM_VECTORS:
                return GlslLimits.MaxVertexUniformVectors;
            case GL.MAX_VARYING_VECTORS:
                return GlslLimits.MaxVaryingVectors;
            case GL.MAX_COMBINED_TEXTURE_IMAGE_UNITS:
                return GlslLimits.MaxCombinedTextureImageUnits;
            case GL.MAX_VERTEX_TEXTURE_IMAGE_UNITS:
                return GlslLimits.MaxVertexTextureImageUnits;
            case GL.MAX_TEXTURE_IMAGE_UNITS:
                return GlslLimits.MaxTextureImageUnits;
            case GL.MAX_FRAGMENT_UNIFORM_VECTORS:
                return GlslLimits.MaxFragmentUniformVectors;
            case GL.COMPRESSED_TEXTURE_FORMATS:
                return CompressedFormats();
            case GL.IMPLEMENTATION_COLOR_READ_FORMAT:
                return GL.RGBA;
            case GL.IMPLEMENTATION_COLOR_READ_TYPE:
                return GL.UNSIGNED_BYTE;
            case GL.VENDOR:
                return "Starling";
            case GL.RENDERER:
                return "Starling CPU";
            case GL.VERSION:
                return "WebGL 1.0 (Starling)";
            case GL.SHADING_LANGUAGE_VERSION:
                return "WebGL GLSL ES 1.0 (Starling)";
            default:
                Error(GL.INVALID_ENUM);
                return null;
        }
    }

    private (int Color, int Alpha, int Depth, int Stencil) TargetBits()
    {
        if (_framebuffer is null)
        {
            var channelBits = DrawingBufferFormat == GLExt.RGBA16F_EXT ? 16 : 8;
            return (channelBits, Attributes.Alpha ? channelBits : 0, Attributes.Depth ? 16 : 0, Attributes.Stencil ? 8 : 0);
        }

        if (Status(_framebuffer) != GL.FRAMEBUFFER_COMPLETE)
        {
            return (0, 0, 0, 0);
        }

        var color = ColorTarget();
        var (bits, alpha) = color?.Format switch
        {
            GL.RGBA4 => (4, 4),
            GL.RGB565 => (5, 0),
            GL.RGB5_A1 => (5, 1),
            GL.RGBA or GLExt.SRGB_ALPHA_EXT or GLExt.SRGB8_ALPHA8_EXT => (8, 8),
            GL.RGB => (8, 0),
            _ => (0, 0),
        };
        // WEBGL_depth_texture: a DEPTH_STENCIL attachment has at least 24 depth bits.
        var depthBits = DepthTarget() is null ? 0 : _framebuffer.Attachments.ContainsKey(GL.DEPTH_STENCIL_ATTACHMENT) ? 24 : 16;
        return (bits, alpha, depthBits, StencilTarget() is null ? 0 : 8);
    }
}
