// SPDX-License-Identifier: Apache-2.0
using System.Buffers.Binary;
using System.Numerics;

namespace Starling.Html.WebGL;

public sealed partial class WebGLRenderingContext
{
    public void Clear(int mask)
    {
        if ((mask & ~(GL.COLOR_BUFFER_BIT | GL.DEPTH_BUFFER_BIT | GL.STENCIL_BUFFER_BIT)) != 0)
        {
            Error(GL.INVALID_VALUE);
            return;
        }

        if (!FramebufferComplete())
        {
            return;
        }

        var (width, height) = TargetSize();
        var (x0, y0, x1, y1) = (0, 0, width, height);
        if (Gl.Enabled.Contains(GL.SCISSOR_TEST))
        {
            var scissor = Gl.Scissor;
            (x0, y0) = (Math.Max(0, scissor.X), Math.Max(0, scissor.Y));
            (x1, y1) = ((int)Math.Min(width, (long)scissor.X + scissor.Width), (int)Math.Min(height, (long)scissor.Y + scissor.Height));
        }

        if (x0 >= x1 || y0 >= y1)
        {
            return;
        }

        Span<byte> clearValue = stackalloc byte[4];
        foreach (var (target, _) in (mask & GL.COLOR_BUFFER_BIT) != 0 ? DrawTargets() : [])
        {
            if (target is { Floats: { } floats } floatImage)
            {
                var write = WriteMask(floatImage);
                for (var y = y0; y < y1; y++)
                {
                    for (var x = x0; x < x1; x++)
                    {
                        for (var c = 0; c < 4; c++)
                        {
                            if (write[c])
                            {
                                floats[(y * width + x) * 4 + c] = floatImage.Store(Gl.ClearColor[c]);
                            }
                        }
                    }
                }
            }

            if (target is { Color: { } color } image)
            {
                for (var c = 0; c < 4; c++)
                {
                    // EXT_sRGB: the clear color is linear, like a fragment color.
                    clearValue[c] = ToByte(image.IsSrgb && c < 3 ? WebGLImage.LinearToSrgb(Gl.ClearColor[c]) : Gl.ClearColor[c]);
                }

                Encode(clearValue, image.Format == GL.RGBA4 || image.Format == GL.RGB5_A1 || image.Format == GL.RGB565 ? GL.RGBA : image.Format, ColorType(image));
                var write = WriteMask(image);
                for (var y = y0; y < y1; y++)
                {
                    for (var x = x0; x < x1; x++)
                    {
                        var at = (y * width + x) * 4;
                        for (var c = 0; c < 4; c++)
                        {
                            if (write[c])
                            {
                                color[at + c] = clearValue[c];
                            }
                        }
                    }
                }
            }
        }

        if ((mask & GL.DEPTH_BUFFER_BIT) != 0 && Gl.DepthMask && DepthTarget() is { } depth)
        {
            for (var y = y0; y < y1; y++)
            {
                depth.AsSpan(y * width + x0, x1 - x0).Fill(Gl.ClearDepth);
            }
        }

        if ((mask & GL.STENCIL_BUFFER_BIT) != 0 && StencilTarget() is { } stencil)
        {
            var writeMask = Gl.StencilFront.WriteMask;
            for (var y = y0; y < y1; y++)
            {
                for (var x = x0; x < x1; x++)
                {
                    ref var value = ref stencil[y * width + x];
                    value = (byte)((value & ~writeMask) | (Gl.ClearStencil & writeMask));
                }
            }
        }

        Drew();
    }

    private void Drew()
    {
        if (_framebuffer is null)
        {
            Changed();
            NoteDrawnFrame();
        }
    }

    private static byte ToByte(float value) => (byte)MathF.Round(Math.Clamp(value, 0, 1) * 255);

    // The type that quantizes writes to a color image.
    private static int ColorType(WebGLImage image) => image.Format switch
    {
        GL.RGBA4 => GL.UNSIGNED_SHORT_4_4_4_4,
        GL.RGB5_A1 => GL.UNSIGNED_SHORT_5_5_5_1,
        GL.RGB565 => GL.UNSIGNED_SHORT_5_6_5,
        _ => image.Type == 0 ? GL.UNSIGNED_BYTE : image.Type,
    };

    private bool[] WriteMask(WebGLImage image)
    {
        var mask = Gl.ColorMask.ToArray();
        mask[3] &= image.HasAlpha;
        return mask;
    }

    public void DrawArrays(int mode, int first, int count) => DrawArrays(mode, first, count, 1, instanced: false);

    // ANGLE_instanced_arrays: an instanced draw runs the range once per
    // instance. A plain draw is instance 0 of one.
    internal void DrawArrays(int mode, int first, int count, int instances, bool instanced)
    {
        // ANGLE_instanced_arrays calls this directly, without the binding's loss check.
        if (_lost)
        {
            return;
        }

        if (!IsMode(mode))
        {
            Error(GL.INVALID_ENUM);
            return;
        }

        if (first < 0 || count < 0 || instances < 0)
        {
            Error(GL.INVALID_VALUE);
            return;
        }

        if (PrepareDraw(instanced) is not { } program)
        {
            return;
        }

        if (count == 0 || instances == 0)
        {
            return;
        }

        if (!AttributesCover(program, (long)first + count - 1, instances))
        {
            Error(GL.INVALID_OPERATION);
            return;
        }

        var indices = new int[count];
        for (var i = 0; i < count; i++)
        {
            indices[i] = first + i;
        }

        Render(program, mode, indices, instances);
    }

    public void DrawElements(int mode, int count, int type, long offset) => DrawElements(mode, count, type, offset, 1, instanced: false);

    internal void DrawElements(int mode, int count, int type, long offset, int instances, bool instanced)
    {
        if (_lost)
        {
            return;
        }

        if (!IsMode(mode) || !(type is GL.UNSIGNED_BYTE or GL.UNSIGNED_SHORT || (type == GL.UNSIGNED_INT && _elementIndexUint is not null)))
        {
            Error(GL.INVALID_ENUM);
            return;
        }

        if (count < 0 || offset < 0 || instances < 0)
        {
            Error(GL.INVALID_VALUE);
            return;
        }

        var size = type switch
        {
            GL.UNSIGNED_BYTE => 1,
            GL.UNSIGNED_SHORT => 2,
            _ => 4,
        };
        if (offset % size != 0)
        {
            Error(GL.INVALID_OPERATION);
            return;
        }

        if (PrepareDraw(instanced) is not { } program)
        {
            return;
        }

        if (_vertexArray.ElementArrayBuffer is not { } elements || offset + (long)count * size > elements.Data.Length)
        {
            Error(GL.INVALID_OPERATION);
            return;
        }

        if (count == 0 || instances == 0)
        {
            return;
        }

        var indices = new int[count];
        var data = elements.Data;
        var max = 0L;
        for (var i = 0; i < count; i++)
        {
            var at = (int)offset + i * size;
            var index = size switch
            {
                1 => data[at],
                2 => BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(at)),
                _ => (long)BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(at)),
            };
            max = Math.Max(max, index);
            indices[i] = (int)Math.Min(index, int.MaxValue);
        }

        // An index past int range is past every buffer, so the range check fails.
        if (max > int.MaxValue || !AttributesCover(program, max, instances))
        {
            Error(GL.INVALID_OPERATION);
            return;
        }

        Render(program, mode, indices, instances);
    }

    private static bool IsMode(int mode) => mode is GL.POINTS or GL.LINES or GL.LINE_LOOP or GL.LINE_STRIP or GL.TRIANGLES or GL.TRIANGLE_STRIP or GL.TRIANGLE_FAN;

    // WebGL 1.0 §6.2 and §6.6: a draw needs a linked program, a complete
    // framebuffer, a buffer for each enabled array and no texture that the
    // draw both samples and renders to. An instanced draw also needs an
    // active attribute from an enabled array with divisor 0
    // (ANGLE_instanced_arrays, Errors).
    private GlslProgram? PrepareDraw(bool instanced)
    {
        if (_program is not { Linked: { } program })
        {
            Error(GL.INVALID_OPERATION);
            return null;
        }

        if (!FramebufferComplete())
        {
            return null;
        }

        foreach (var attribute in _vertexArray.Attributes)
        {
            if (attribute.Enabled && attribute.Buffer is null)
            {
                Error(GL.INVALID_OPERATION);
                return null;
            }
        }

        if (instanced && !HasPerVertexArray(program))
        {
            Error(GL.INVALID_OPERATION);
            return null;
        }

        // EXT_float_blend: without it, blending into a 32-bit float color
        // buffer is an INVALID_OPERATION error.
        if (Gl.Enabled.Contains(GL.BLEND) && DrawTargets().Exists(static t => t.Image is { Floats: not null, Type: GL.FLOAT }) && _floatBlend is null)
        {
            Error(GL.INVALID_OPERATION);
            return null;
        }

        // WEBGL_draw_buffers: without #extension GL_EXT_draw_buffers,
        // gl_FragColor reaches only draw buffer 0, so other draw buffers are
        // an error unless no color channel is written.
        if (_framebuffer is { } bound && !program.Fragment.DrawBuffers && bound.DrawBuffers.AsSpan(1).ContainsAnyExcept(GL.NONE) && Gl.ColorMask.Any(static c => c))
        {
            Error(GL.INVALID_OPERATION);
            return null;
        }

        if (_framebuffer is not null && SamplesAttachedTexture(program))
        {
            Error(GL.INVALID_OPERATION);
            return null;
        }

        return program;
    }

    private bool SamplesAttachedTexture(GlslProgram program)
    {
        foreach (var attachment in _framebuffer!.Attachments.Values)
        {
            if (attachment is not WebGLAttachment.Texture { Tex: var texture })
            {
                continue;
            }

            foreach (var uniform in program.ActiveUniforms)
            {
                if (!uniform.ElementType.IsSampler)
                {
                    continue;
                }

                for (var i = 0; i < uniform.Size; i++)
                {
                    var unit = (int)program.Uniforms[uniform.ValueOffset + i];
                    var bound = uniform.ElementType.Kind == GlslKind.Sampler2D ? _textures2D[unit] : _texturesCube[unit];
                    if (bound == texture)
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private bool HasPerVertexArray(GlslProgram program)
    {
        foreach (var (variable, location) in program.Attributes)
        {
            for (var column = 0; column < variable.Type.Columns; column++)
            {
                if (_vertexArray.Attributes[location + column] is { Enabled: true, Divisor: 0 })
                {
                    return true;
                }
            }
        }

        return false;
    }

    // WebGL 1.0 §6.6: every enabled array a program reads must hold the
    // vertex. An instanced array must hold the element of the last instance.
    private bool AttributesCover(GlslProgram program, long lastVertex, int instances)
    {
        foreach (var (variable, location) in program.Attributes)
        {
            for (var column = 0; column < variable.Type.Columns; column++)
            {
                var attribute = _vertexArray.Attributes[location + column];
                if (!attribute.Enabled)
                {
                    continue;
                }

                var last = attribute.Divisor == 0 ? lastVertex : (instances - 1) / attribute.Divisor;
                var stride = attribute.Stride == 0 ? attribute.Size * TypeSize(attribute.Type) : attribute.Stride;
                var end = attribute.Offset + last * stride + attribute.Size * TypeSize(attribute.Type);
                if (end > attribute.Buffer!.Data.Length)
                {
                    return false;
                }
            }
        }

        return true;
    }

    private void Render(GlslProgram program, int mode, int[] indices, int instances)
    {
        // A framebuffer without a color attachment still takes depth and
        // stencil writes; its first attachment gives the size.
        var size = ColorTarget() ?? _framebuffer?.Attachments.Values.Select(static a => a.Image).OfType<WebGLImage>().FirstOrDefault();
        if (size is null)
        {
            return;
        }

        // WEBGL_draw_buffers: draw buffer i takes gl_FragData[i]; a shader with
        // the directive that writes gl_FragColor sends it to every draw buffer.
        var shader = program.Fragment;
        var colors = DrawTargets()
            .Where(t => (t.Image.Color is not null || t.Image.Floats is not null) && (shader.DrawBuffers || t.Buffer == 0))
            .Select(t => (t.Image, shader.DrawBuffers && shader.WritesFragData ? t.Buffer : 0))
            .ToArray();
        var pipeline = new WebGLPipeline(this, program, size, colors, DepthTarget(), StencilTarget());
        var vertices = new Dictionary<int, WebGLVertex>();
        for (var instance = 0; instance < instances; instance++)
        {
            vertices.Clear();
            Assemble(pipeline, mode, indices, instance, vertices);
        }

        Drew();
    }

    private static void Assemble(WebGLPipeline pipeline, int mode, int[] indices, int instance, Dictionary<int, WebGLVertex> vertices)
    {
        WebGLVertex Vertex(int index)
        {
            if (!vertices.TryGetValue(index, out var vertex))
            {
                vertex = pipeline.ShadeVertex(index, instance);
                vertices[index] = vertex;
            }

            return vertex;
        }

        var count = indices.Length;
        switch (mode)
        {
            case GL.POINTS:
                foreach (var index in indices)
                {
                    pipeline.Point(Vertex(index));
                }

                break;
            case GL.LINES:
                for (var i = 0; i + 1 < count; i += 2)
                {
                    pipeline.Line(Vertex(indices[i]), Vertex(indices[i + 1]));
                }

                break;
            case GL.LINE_STRIP or GL.LINE_LOOP:
                for (var i = 0; i + 1 < count; i++)
                {
                    pipeline.Line(Vertex(indices[i]), Vertex(indices[i + 1]));
                }

                if (mode == GL.LINE_LOOP && count > 1)
                {
                    pipeline.Line(Vertex(indices[count - 1]), Vertex(indices[0]));
                }

                break;
            case GL.TRIANGLES:
                for (var i = 0; i + 2 < count; i += 3)
                {
                    pipeline.Triangle(Vertex(indices[i]), Vertex(indices[i + 1]), Vertex(indices[i + 2]));
                }

                break;
            case GL.TRIANGLE_STRIP:
                for (var i = 0; i + 2 < count; i++)
                {
                    if (i % 2 == 0)
                    {
                        pipeline.Triangle(Vertex(indices[i]), Vertex(indices[i + 1]), Vertex(indices[i + 2]));
                    }
                    else
                    {
                        pipeline.Triangle(Vertex(indices[i + 1]), Vertex(indices[i]), Vertex(indices[i + 2]));
                    }
                }

                break;
            default:
                for (var i = 1; i + 1 < count; i++)
                {
                    pipeline.Triangle(Vertex(indices[0]), Vertex(indices[i]), Vertex(indices[i + 1]));
                }

                break;
        }
    }

    // The vertex fetch of OpenGL ES 2.0 §2.8: an enabled array, else the
    // current value. An instanced array gives element instance / divisor.
    private void FetchAttribute(int location, int vertex, int instance, Span<float> value)
    {
        var attribute = _vertexArray.Attributes[location];
        if (!attribute.Enabled)
        {
            _currentAttributes[location].CopyTo(value);
            return;
        }

        var size = TypeSize(attribute.Type);
        var stride = attribute.Stride == 0 ? attribute.Size * size : attribute.Stride;
        var element = attribute.Divisor == 0 ? vertex : instance / attribute.Divisor;
        var data = attribute.Buffer!.Data.AsSpan((int)(attribute.Offset + (long)element * stride));
        value[0] = 0;
        value[1] = 0;
        value[2] = 0;
        value[3] = 1;
        for (var c = 0; c < attribute.Size; c++)
        {
            var bytes = data.Slice(c * size, size);
            value[c] = attribute.Type switch
            {
                GL.FLOAT => BitConverter.ToSingle(bytes),
                GL.BYTE => attribute.Normalized ? Math.Max((sbyte)bytes[0] / 127f, -1) : (sbyte)bytes[0],
                GL.UNSIGNED_BYTE => attribute.Normalized ? bytes[0] / 255f : bytes[0],
                GL.SHORT => attribute.Normalized ? Math.Max(BitConverter.ToInt16(bytes) / 32767f, -1) : BitConverter.ToInt16(bytes),
                _ => attribute.Normalized ? BitConverter.ToUInt16(bytes) / 65535f : BitConverter.ToUInt16(bytes),
            };
        }
    }

    /// <summary>The completeness of a texture for sampling (OpenGL ES 2.0 §3.7.10
    /// with the WebGL 1.0 rules for sides that are not powers of two).</summary>
    private static bool IsComplete(WebGLTexture texture, bool floatLinear, bool halfLinear)
    {
        var faces = texture.Faces;
        if (faces.Length == 0 || faces[0][0] is not { Width: > 0, Height: > 0 } base0)
        {
            return false;
        }

        foreach (var levels in faces)
        {
            if (levels[0] is not { } image || image.Width != base0.Width || image.Height != base0.Height || image.Format != base0.Format)
            {
                return false;
            }
        }

        var powerOfTwo = BitOperations.IsPow2(base0.Width) && BitOperations.IsPow2(base0.Height);
        var mipmapped = texture.MinFilter is not (GL.NEAREST or GL.LINEAR);
        // OES_texture_float and OES_texture_half_float: a float texture filters
        // only with NEAREST unless the matching _linear extension is enabled.
        if (base0.Floats is not null && !(base0.Type == GL.FLOAT ? floatLinear : halfLinear) && (texture.MagFilter != GL.NEAREST || texture.MinFilter is not (GL.NEAREST or GL.NEAREST_MIPMAP_NEAREST)))
        {
            return false;
        }

        if (!powerOfTwo && (mipmapped || texture.WrapS != GL.CLAMP_TO_EDGE || texture.WrapT != GL.CLAMP_TO_EDGE))
        {
            return false;
        }

        if (!mipmapped)
        {
            return true;
        }

        foreach (var levels in faces)
        {
            var (width, height) = (base0.Width, base0.Height);
            for (var level = 1; width > 1 || height > 1; level++)
            {
                (width, height) = (Math.Max(1, width / 2), Math.Max(1, height / 2));
                if (levels[level] is not { } image || image.Width != width || image.Height != height || image.Format != base0.Format)
                {
                    return false;
                }
            }
        }

        return true;
    }

    /// <summary>The state one draw reads: shaders, uniforms, textures and targets.</summary>
    private sealed class WebGLPipeline : IGlslTextures
    {
        private readonly WebGLRenderingContext _context;
        private readonly GlslProgram _program;
        private readonly ColorOutput[] _targets;
        private readonly int _outputSlots;
        private readonly float[]? _depth;
        private readonly byte[]? _stencil;
        private readonly float[] _vertexBase;
        private readonly float[] _fragmentBase;
        private readonly GlslMachine _vertex;
        private readonly List<FragmentWorker> _workers = [];
        private readonly WebGLTexture?[] _units2D;
        private readonly WebGLTexture?[] _unitsCube;
        private readonly int _varyingSlots;
        private readonly int _width;
        private readonly int _height;
        private readonly (int X0, int Y0, int X1, int Y1) _bounds;
        private readonly bool _depthTest;
        private readonly bool _stencilTest;
        private readonly bool _blend;
        private readonly bool _quads;

        public WebGLPipeline(WebGLRenderingContext context, GlslProgram program, WebGLImage size, (WebGLImage Image, int Source)[] colors, float[]? depth, byte[]? stencil)
        {
            _context = context;
            _program = program;
            _depth = depth;
            _stencil = stencil;
            (_width, _height) = (size.Width, size.Height);
            _vertexBase = program.Vertex.Memory.ToArray();
            _fragmentBase = program.Fragment.Memory.ToArray();
            foreach (var uniform in program.ActiveUniforms)
            {
                var values = program.Uniforms.AsSpan(uniform.ValueOffset, uniform.Type.Slots);
                if (uniform.VertexOffset >= 0)
                {
                    values.CopyTo(_vertexBase.AsSpan(uniform.VertexOffset));
                }

                if (uniform.FragmentOffset >= 0)
                {
                    values.CopyTo(_fragmentBase.AsSpan(uniform.FragmentOffset));
                }
            }

            var gl = context.Gl;
            var (near, far) = gl.DepthRange;
            foreach (var (shader, memory) in new[] { (program.Vertex, _vertexBase), (program.Fragment, _fragmentBase) })
            {
                if (shader.DepthRange >= 0)
                {
                    (memory[shader.DepthRange], memory[shader.DepthRange + 1], memory[shader.DepthRange + 2]) = (near, far, far - near);
                }
            }

            _vertex = new GlslMachine(_vertexBase.ToArray()) { Textures = this };
            var (floatLinear, halfLinear) = (context._textureFloatLinear is not null, context._textureHalfFloatLinear is not null);
            _units2D = context._textures2D.Select(t => t is not null && IsComplete(t, floatLinear, halfLinear) ? t : null).ToArray();
            _unitsCube = context._texturesCube.Select(t => t is not null && IsComplete(t, floatLinear, halfLinear) ? t : null).ToArray();
            _varyingSlots = program.Varyings.Sum(static v => v.Slots);
            var viewport = gl.Viewport;
            var bounds = (X0: Math.Max(0, viewport.X), Y0: Math.Max(0, viewport.Y), X1: (int)Math.Min(_width, (long)viewport.X + viewport.Width), Y1: (int)Math.Min(_height, (long)viewport.Y + viewport.Height));
            if (gl.Enabled.Contains(GL.SCISSOR_TEST))
            {
                var scissor = gl.Scissor;
                bounds = (Math.Max(bounds.X0, scissor.X), Math.Max(bounds.Y0, scissor.Y),
                    (int)Math.Min(bounds.X1, (long)scissor.X + scissor.Width), (int)Math.Min(bounds.Y1, (long)scissor.Y + scissor.Height));
            }

            _bounds = bounds;
            _targets = colors.Select(c => new ColorOutput(c.Image, c.Source, context.WriteMask(c.Image), ColorType(c.Image),
                c.Image.Floats is null ? gl.BlendColor.Select(static v => Math.Clamp(v, 0, 1)).ToArray() : gl.BlendColor.ToArray())).ToArray();
            _outputSlots = 4 * (colors.Length == 0 ? 1 : colors.Max(static c => c.Source) + 1);
            _depthTest = depth is not null && gl.Enabled.Contains(GL.DEPTH_TEST);
            _stencilTest = stencil is not null && gl.Enabled.Contains(GL.STENCIL_TEST);
            _blend = gl.Enabled.Contains(GL.BLEND);
            // The implicit level of detail changes a sample only when the
            // minification and magnification filters differ.
            var lodMatters = program.Fragment.Samples && _units2D.Concat(_unitsCube).Any(static t => t is not null && (t.MinFilter != t.MagFilter || t.MaxAnisotropy > 1));
            _quads = program.Fragment.Derivatives || lodMatters;
            _workers.Add(NewWorker());
        }

        /// <summary>The state one thread needs to shade fragments.</summary>
        /// <summary>A color image a draw writes, the gl_FragData element it
        /// takes, and its write mask, quantizing type and blend constant.</summary>
        private sealed record ColorOutput(WebGLImage Image, int Source, bool[] WriteMask, int ColorType, float[] BlendConstant);

        private sealed class FragmentWorker(GlslMachine machine, float[] varyings, GlslQuad? quad, int outputSlots)
        {
            public GlslMachine Machine { get; } = machine;

            public float[] Varyings { get; } = varyings;

            public GlslQuad? Quad { get; } = quad;

            public float[] LaneOutputs { get; } = new float[4 * outputSlots];

            public FragmentInput[] LaneInputs { get; } = new FragmentInput[4];

            public bool[] LaneDiscarded { get; } = new bool[4];

            public float[] LaneDepths { get; } = new float[4];
        }

        private FragmentWorker NewWorker()
        {
            var quad = _quads ? new GlslQuad() : null;
            return new FragmentWorker(new GlslMachine(_fragmentBase.ToArray()) { Textures = this, Quad = quad }, new float[_varyingSlots], quad, _outputSlots);
        }

        /// <summary>The fixed inputs of one fragment. <see cref="Covered"/> is
        /// false for a helper invocation, which runs only to give its quad
        /// neighbors their derivatives.</summary>
        private record struct FragmentInput(bool Covered, float Z, float InverseW, float PointS, float PointT);

        /// <summary>Gives the inputs of the fragment at a pixel and writes its
        /// varyings.</summary>
        private delegate FragmentInput Interpolate(int x, int y, float[] varyings);

        public WebGLVertex ShadeVertex(int index, int instance)
        {
            var shader = _program.Vertex;
            var machine = _vertex;
            Restore(_vertexBase, machine.M, shader.Writable);
            Span<float> value = stackalloc float[4];
            foreach (var (variable, location) in _program.Attributes)
            {
                var type = variable.Type;
                for (var column = 0; column < type.Columns; column++)
                {
                    _context.FetchAttribute(location + column, index, instance, value);
                    value[..type.Rows].CopyTo(machine.M.AsSpan(variable.Offset + column * type.Rows));
                }
            }

            machine.Iterations = 0;
            machine.Discarded = false;
            shader.Main(machine);
            var M = machine.M;
            var varyings = new float[_varyingSlots];
            var at = 0;
            foreach (var (vertexOffset, _, slots) in _program.Varyings)
            {
                Array.Copy(M, vertexOffset, varyings, at, slots);
                at += slots;
            }

            return new WebGLVertex(new Vector4(M[shader.Output], M[shader.Output + 1], M[shader.Output + 2], M[shader.Output + 3]), M[shader.Special], varyings);
        }

        private Vector3 ToWindow(Vector4 clip)
        {
            var viewport = _context.Gl.Viewport;
            var (near, far) = _context.Gl.DepthRange;
            var ndc = new Vector3(clip.X, clip.Y, clip.Z) / clip.W;
            return new Vector3(
                (ndc.X + 1) * viewport.Width / 2 + viewport.X,
                (ndc.Y + 1) * viewport.Height / 2 + viewport.Y,
                ndc.Z * (far - near) / 2 + (near + far) / 2);
        }

        // OpenGL ES 2.0 §3.3: a point is a square of gl_PointSize pixels
        // around its center, clipped by its center only.
        public void Point(WebGLVertex vertex)
        {
            var clip = vertex.Position;
            if (!(clip.W > 0) || Math.Abs(clip.X) > clip.W || Math.Abs(clip.Y) > clip.W || Math.Abs(clip.Z) > clip.W)
            {
                return;
            }

            var center = ToWindow(clip);
            var size = Math.Clamp(vertex.PointSize, 1, MaxPointSize);
            var (x0, x1) = ((int)MathF.Floor(center.X - size / 2 + 0.5f), (int)MathF.Floor(center.X + size / 2 + 0.5f));
            var (y0, y1) = ((int)MathF.Floor(center.Y - size / 2 + 0.5f), (int)MathF.Floor(center.Y + size / 2 + 0.5f));
            var (minX, maxX) = (Math.Max(x0, Math.Max(0, ScissorX0)), Math.Min(x1, ScissorX1) - 1);
            var (minY, maxY) = (Math.Max(y0, Math.Max(0, ScissorY0)), Math.Min(y1, ScissorY1) - 1);
            var inverseW = 1 / clip.W;
            Cover(minX, minY, maxX, maxY, true, (x, y, varyings) =>
            {
                Array.Copy(vertex.Varyings, varyings, varyings.Length);
                var coordS = (x + 0.5f - center.X) / size + 0.5f;
                var coordT = 0.5f - (y + 0.5f - center.Y) / size;
                return new FragmentInput(x >= minX && x <= maxX && y >= minY && y <= maxY, center.Z, inverseW, coordS, coordT);
            });
        }

        // Points may cover pixels outside the viewport, so they use the
        // framebuffer and scissor bounds only.
        private int ScissorX0 => _context.Gl.Enabled.Contains(GL.SCISSOR_TEST) ? _context.Gl.Scissor.X : 0;

        private int ScissorY0 => _context.Gl.Enabled.Contains(GL.SCISSOR_TEST) ? _context.Gl.Scissor.Y : 0;

        private int ScissorX1 => (int)Math.Min(_width, _context.Gl.Enabled.Contains(GL.SCISSOR_TEST) ? (long)_context.Gl.Scissor.X + _context.Gl.Scissor.Width : _width);

        private int ScissorY1 => (int)Math.Min(_height, _context.Gl.Enabled.Contains(GL.SCISSOR_TEST) ? (long)_context.Gl.Scissor.Y + _context.Gl.Scissor.Height : _height);

        public void Line(WebGLVertex a, WebGLVertex b)
        {
            if (!ClipLine(ref a, ref b))
            {
                return;
            }

            var (wa, wb) = (ToWindow(a.Position), ToWindow(b.Position));
            var (dx, dy) = (wb.X - wa.X, wb.Y - wa.Y);
            var xMajor = Math.Abs(dx) >= Math.Abs(dy);
            var length = xMajor ? dx : dy;
            if (length == 0)
            {
                return;
            }

            var worker = _workers[0];
            var varyings = worker.Varyings;
            var (start, end) = xMajor ? (wa.X, wb.X) : (wa.Y, wb.Y);
            var step = Math.Sign(length);
            // OpenGL ES 2.0 §3.4.1, approximated: one pixel per column (or row)
            // whose center lies in [start, end).
            var first = (int)MathF.Round(start);
            var last = (int)MathF.Round(end);
            for (var major = first; major != last; major += step)
            {
                var t = Math.Clamp((major + 0.5f - start) / length, 0, 1);
                var minor = (xMajor ? wa.Y + t * dy : wa.X + t * dx);
                var (x, y) = xMajor ? (major, (int)MathF.Floor(minor)) : ((int)MathF.Floor(minor), major);
                if (x < _bounds.X0 || y < _bounds.Y0 || x >= _bounds.X1 || y >= _bounds.Y1)
                {
                    continue;
                }

                var (ia, ib) = (1 / a.Position.W, 1 / b.Position.W);
                var w = (1 - t) * ia + t * ib;
                for (var k = 0; k < varyings.Length; k++)
                {
                    varyings[k] = ((1 - t) * a.Varyings[k] * ia + t * b.Varyings[k] * ib) / w;
                }

                Shade(worker, x, y, new FragmentInput(true, wa.Z + t * (wb.Z - wa.Z), w, 0, 0), true);
            }
        }

        // OpenGL ES 2.0 §2.13: clip in homogeneous coordinates before dividing by w.
        private static bool ClipLine(ref WebGLVertex a, ref WebGLVertex b) =>
            ClipAgainstPlane(ref a, ref b, a.Position.W + a.Position.Z, b.Position.W + b.Position.Z)
            && ClipAgainstPlane(ref a, ref b, a.Position.W - a.Position.Z, b.Position.W - b.Position.Z)
            && a.Position.W > 0 && b.Position.W > 0;

        private static bool ClipAgainstPlane(ref WebGLVertex a, ref WebGLVertex b, float da, float db)
        {
            if (da < 0 && db < 0)
            {
                return false;
            }

            if (da < 0)
            {
                a = Lerp(a, b, da / (da - db));
            }
            else if (db < 0)
            {
                b = Lerp(b, a, db / (db - da));
            }

            return true;
        }

        private static WebGLVertex Lerp(WebGLVertex a, WebGLVertex b, float t)
        {
            var varyings = new float[a.Varyings.Length];
            for (var k = 0; k < varyings.Length; k++)
            {
                varyings[k] = a.Varyings[k] + t * (b.Varyings[k] - a.Varyings[k]);
            }

            return new WebGLVertex(Vector4.Lerp(a.Position, b.Position, t), a.PointSize, varyings);
        }

        public void Triangle(WebGLVertex a, WebGLVertex b, WebGLVertex c)
        {
            // OpenGL ES 2.0 §2.13: clipping against the near plane (z = -w);
            // the far plane and the sides cut fragments, not vertices.
            List<WebGLVertex> polygon = [a, b, c];
            if (a.Position.Z < -a.Position.W || b.Position.Z < -b.Position.W || c.Position.Z < -c.Position.W)
            {
                polygon = ClipNear(polygon);
            }

            for (var i = 1; i + 1 < polygon.Count; i++)
            {
                Rasterize(polygon[0], polygon[i], polygon[i + 1]);
            }
        }

        private static List<WebGLVertex> ClipNear(List<WebGLVertex> polygon)
        {
            var result = new List<WebGLVertex>();
            for (var i = 0; i < polygon.Count; i++)
            {
                var (current, next) = (polygon[i], polygon[(i + 1) % polygon.Count]);
                var (dc, dn) = (current.Position.Z + current.Position.W, next.Position.Z + next.Position.W);
                if (dc >= 0)
                {
                    result.Add(current);
                }

                if ((dc >= 0) != (dn >= 0))
                {
                    result.Add(Lerp(current, next, dc / (dc - dn)));
                }
            }

            return result;
        }

        private void Rasterize(WebGLVertex a, WebGLVertex b, WebGLVertex c)
        {
            if (!(a.Position.W > 0 && b.Position.W > 0 && c.Position.W > 0))
            {
                return;
            }

            var (p0, p1, p2) = (ToWindow(a.Position), ToWindow(b.Position), ToWindow(c.Position));
            var area = (p1.X - p0.X) * (p2.Y - p0.Y) - (p2.X - p0.X) * (p1.Y - p0.Y);
            if (area == 0 || !float.IsFinite(area))
            {
                return;
            }

            var gl = _context.Gl;
            var counterClockwise = area > 0;
            var front = counterClockwise == (gl.FrontFace == GL.CCW);
            if (gl.Enabled.Contains(GL.CULL_FACE) && (gl.CullFace == GL.FRONT_AND_BACK || (gl.CullFace == GL.FRONT) == front))
            {
                return;
            }

            // Orient the edges so the inside is on the positive side.
            if (!counterClockwise)
            {
                (b, c) = (c, b);
                (p1, p2) = (p2, p1);
                area = -area;
            }

            var offset = 0f;
            if (gl.Enabled.Contains(GL.POLYGON_OFFSET_FILL))
            {
                var dzdx = Math.Abs(((p1.Z - p0.Z) * (p2.Y - p0.Y) - (p2.Z - p0.Z) * (p1.Y - p0.Y)) / area);
                var dzdy = Math.Abs(((p2.Z - p0.Z) * (p1.X - p0.X) - (p1.Z - p0.Z) * (p2.X - p0.X)) / area);
                offset = Math.Max(dzdx, dzdy) * gl.PolygonOffset.Factor + gl.PolygonOffset.Units / (1 << 24);
            }

            var minX = Math.Max(_bounds.X0, (int)MathF.Floor(Math.Min(p0.X, Math.Min(p1.X, p2.X))));
            var maxX = Math.Min(_bounds.X1 - 1, (int)MathF.Ceiling(Math.Max(p0.X, Math.Max(p1.X, p2.X))));
            var minY = Math.Max(_bounds.Y0, (int)MathF.Floor(Math.Min(p0.Y, Math.Min(p1.Y, p2.Y))));
            var maxY = Math.Min(_bounds.Y1 - 1, (int)MathF.Ceiling(Math.Max(p0.Y, Math.Max(p1.Y, p2.Y))));
            var (ia, ib, ic) = (1 / a.Position.W, 1 / b.Position.W, 1 / c.Position.W);
            var (nza, nzb, nzc) = (a.Position.Z * ia, b.Position.Z * ib, c.Position.Z * ic);
            var (va, vb, vc) = (a.Varyings, b.Varyings, c.Varyings);
            var bounds = (minX, minY, maxX, maxY);
            Cover(minX, minY, maxX, maxY, front, (x, y, varyings) =>
            {
                var (px, py) = (x + 0.5f, y + 0.5f);
                var w0 = Edge(p1, p2, px, py);
                var w1 = Edge(p2, p0, px, py);
                var w2 = Edge(p0, p1, px, py);
                var (b0, b1, b2) = (w0 / area, w1 / area, w2 / area);
                var ndcZ = b0 * nza + b1 * nzb + b2 * nzc;
                var covered = Inside(w0, p1, p2) && Inside(w1, p2, p0) && Inside(w2, p0, p1) && ndcZ is >= -1 and <= 1
                    && x >= bounds.minX && x <= bounds.maxX && y >= bounds.minY && y <= bounds.maxY;
                var w = b0 * ia + b1 * ib + b2 * ic;
                for (var k = 0; k < varyings.Length; k++)
                {
                    varyings[k] = (b0 * va[k] * ia + b1 * vb[k] * ib + b2 * vc[k] * ic) / w;
                }

                var z = b0 * p0.Z + b1 * p1.Z + b2 * p2.Z + offset;
                return new FragmentInput(covered, Math.Clamp(z, 0, 1), w, 0, 0);
            });
        }

        // Shades the covered fragments of a pixel rectangle. A shader that
        // reads derivatives runs in aligned 2×2 quads, with helper invocations
        // for the pixels a quad does not cover (OpenGL ES 2.0 §3.8.2 and
        // OES_standard_derivatives).
        private void Cover(int minX, int minY, int maxX, int maxY, bool front, Interpolate interpolate)
        {
            // Bands of whole quad rows shade in parallel. A triangle writes each
            // pixel once, so the bands never touch the same pixel.
            var quadRows = ((maxY - (minY & ~1)) >> 1) + 1;
            var bands = Math.Min(Math.Min(Environment.ProcessorCount, MaxWorkers), quadRows);
            if (bands < 2 || (long)(maxX - minX + 1) * (maxY - minY + 1) < ParallelPixels)
            {
                CoverBand(_workers[0], minX, minY, maxX, maxY, 0, 1, front, interpolate);
                return;
            }

            while (_workers.Count < bands)
            {
                _workers.Add(NewWorker());
            }

            Parallel.For(0, bands, band => CoverBand(_workers[band], minX, minY, maxX, maxY, band, bands, front, interpolate));
        }

        // Shades the quad rows band, band + bands, … of the rectangle.
        private void CoverBand(FragmentWorker worker, int minX, int minY, int maxX, int maxY, int band, int bands, bool front, Interpolate interpolate)
        {
            var varyings = worker.Varyings;
            var (inputs, outputs, discarded) = (worker.LaneInputs, worker.LaneOutputs, worker.LaneDiscarded);
            for (var qy = (minY & ~1) + 2 * band; qy <= maxY; qy += 2 * bands)
            {
                if (worker.Quad is not { } quad)
                {
                    for (var y = Math.Max(qy, minY); y <= Math.Min(qy + 1, maxY); y++)
                    {
                        for (var x = minX; x <= maxX; x++)
                        {
                            var input = interpolate(x, y, varyings);
                            if (input.Covered)
                            {
                                Shade(worker, x, y, input, front);
                            }
                        }
                    }

                    continue;
                }

                for (var qx = minX & ~1; qx <= maxX; qx += 2)
                {
                    var any = false;
                    for (var lane = 0; lane < 4; lane++)
                    {
                        inputs[lane] = interpolate(qx + (lane & 1), qy + (lane >> 1), varyings);
                        any |= inputs[lane].Covered;
                    }

                    if (!any)
                    {
                        continue;
                    }

                    // A run reads the derivatives the run before recorded, so
                    // the quad reruns until they stop changing; nested
                    // derivatives need one more run per level.
                    quad.Reset();
                    do
                    {
                        quad.BeginRun();
                        for (var lane = 0; lane < 4; lane++)
                        {
                            var (x, y) = (qx + (lane & 1), qy + (lane >> 1));
                            interpolate(x, y, varyings);
                            quad.Lane = lane;
                            discarded[lane] = !Run(worker.Machine, x, y, inputs[lane], front, varyings);
                            worker.Machine.M.AsSpan(_program.Fragment.Output, _outputSlots).CopyTo(outputs.AsSpan(lane * _outputSlots));
                            worker.LaneDepths[lane] = Depth(worker.Machine, inputs[lane].Z);
                        }
                    }
                    while (!quad.Stable() && quad.Runs < MaxQuadRuns);

                    for (var lane = 0; lane < 4; lane++)
                    {
                        if (inputs[lane].Covered && !discarded[lane])
                        {
                            Write(qx + (lane & 1), qy + (lane >> 1), worker.LaneDepths[lane], front, outputs.AsSpan(lane * _outputSlots, _outputSlots));
                        }
                    }
                }
            }
        }

        // Evaluates an edge from its lower endpoint, so two triangles that
        // share it get exactly opposite values: no pixel on the edge is shaded
        // twice or missed.
        private static float Edge(Vector3 a, Vector3 b, float x, float y) =>
            a.Y > b.Y || (a.Y == b.Y && a.X > b.X)
                ? -((a.X - b.X) * (y - b.Y) - (a.Y - b.Y) * (x - b.X))
                : (b.X - a.X) * (y - a.Y) - (b.Y - a.Y) * (x - a.X);

        // The top-left rule: a pixel center on an edge belongs to the
        // triangle only for a top or a left edge.
        private static bool Inside(float w, Vector3 a, Vector3 b)
        {
            if (w != 0)
            {
                return w > 0;
            }

            var (dx, dy) = (b.X - a.X, b.Y - a.Y);
            return dy < 0 || (dy == 0 && dx > 0);
        }

        private void Shade(FragmentWorker worker, int x, int y, FragmentInput input, bool front)
        {
            if (Run(worker.Machine, x, y, input, front, worker.Varyings))
            {
                Write(x, y, Depth(worker.Machine, input.Z), front, worker.Machine.M.AsSpan(_program.Fragment.Output, _outputSlots));
            }
        }

        // The window depth of the fragment the machine just shaded: z, or
        // EXT_frag_depth's gl_FragDepthEXT clamped to [0, 1].
        private float Depth(GlslMachine machine, float z) =>
            _program.Fragment.FragDepth is var slot and >= 0 ? Math.Clamp(machine.M[slot], 0, 1) : z;

        // Runs the fragment shader. Gives false when it discards the fragment.
        private bool Run(GlslMachine machine, int x, int y, FragmentInput input, bool front, float[] varyings)
        {
            var shader = _program.Fragment;
            var M = machine.M;
            Restore(_fragmentBase, M, shader.Writable);
            var at = 0;
            foreach (var (_, fragmentOffset, slots) in _program.Varyings)
            {
                Array.Copy(varyings, at, M, fragmentOffset, slots);
                at += slots;
            }

            (M[shader.Special], M[shader.Special + 1], M[shader.Special + 2], M[shader.Special + 3]) = (x + 0.5f, y + 0.5f, input.Z, input.InverseW);
            M[shader.FrontFacing] = front ? 1 : 0;
            (M[shader.PointCoord], M[shader.PointCoord + 1]) = (input.PointS, input.PointT);
            if (shader.FragDepth >= 0)
            {
                M[shader.FragDepth] = input.Z;
            }
            machine.Iterations = 0;
            machine.Discarded = false;
            shader.Main(machine);
            return !machine.Discarded;
        }

        private static void Restore(float[] initial, float[] memory, (int Offset, int Slots)[] writable)
        {
            foreach (var (offset, slots) in writable)
            {
                Array.Copy(initial, offset, memory, offset, slots);
            }
        }

        // The per-fragment operations of OpenGL ES 2.0 §4.1 for a shaded fragment.
        private void Write(int x, int y, float z, bool front, ReadOnlySpan<float> output)
        {
            var index = y * _width + x;
            var gl = _context.Gl;
            if (_stencilTest)
            {
                var state = front ? gl.StencilFront : gl.StencilBack;
                if (!Compare(state.Func, state.Ref & state.ValueMask & 255, _stencil![index] & state.ValueMask & 255))
                {
                    UpdateStencil(index, state, state.Fail);
                    return;
                }
            }

            if (_depthTest)
            {
                if (!Compare(gl.DepthFunc, z, _depth![index]))
                {
                    if (_stencilTest)
                    {
                        UpdateStencil(index, front ? gl.StencilFront : gl.StencilBack, (front ? gl.StencilFront : gl.StencilBack).DepthFail);
                    }

                    return;
                }

                if (gl.DepthMask)
                {
                    _depth[index] = z;
                }
            }

            if (_stencilTest)
            {
                var state = front ? gl.StencilFront : gl.StencilBack;
                UpdateStencil(index, state, state.Pass);
            }

            foreach (var target in _targets)
            {
                WriteColor(target, index * 4, output.Slice(target.Source * 4, 4));
            }
        }

        private static bool Compare(int func, float value, float stored) => func switch
        {
            GL.NEVER => false,
            GL.LESS => value < stored,
            GL.EQUAL => value == stored,
            GL.LEQUAL => value <= stored,
            GL.GREATER => value > stored,
            GL.NOTEQUAL => value != stored,
            GL.GEQUAL => value >= stored,
            _ => true,
        };

        private void UpdateStencil(int index, StencilState state, int op)
        {
            var stored = _stencil![index];
            var value = op switch
            {
                GL.ZERO => 0,
                GL.REPLACE => state.Ref & 255,
                GL.INCR => Math.Min(stored + 1, 255),
                GL.DECR => Math.Max(stored - 1, 0),
                GL.INVERT => ~stored & 255,
                GL.INCR_WRAP => (stored + 1) & 255,
                GL.DECR_WRAP => (stored - 1) & 255,
                _ => stored,
            };
            _stencil[index] = (byte)((stored & ~state.WriteMask) | (value & state.WriteMask));
        }

        private void WriteColor(ColorOutput target, int at, ReadOnlySpan<float> output)
        {
            // EXT_color_buffer_half_float §3.8.2 and §4.1.6: only a fixed-point
            // buffer clamps the output, the blend inputs and the result.
            var floats = target.Image.Floats;
            if (floats is null && target.Image.Color is null)
            {
                return;
            }

            Span<float> value = stackalloc float[4];
            for (var c = 0; c < 4; c++)
            {
                value[c] = floats is null ? Math.Clamp(float.IsNaN(output[c]) ? 0 : output[c], 0, 1) : output[c];
            }

            if (_blend)
            {
                Span<float> source = stackalloc float[4];
                Span<float> destination = stackalloc float[4];
                value.CopyTo(source);
                for (var c = 0; c < 4; c++)
                {
                    // EXT_sRGB: blending reads linear destination colors.
                    destination[c] = floats is not null ? floats[at + c]
                        : target.Image.IsSrgb && c < 3 ? WebGLImage.SrgbToLinear[target.Image.Color![at + c]]
                        : target.Image.Color![at + c] / 255f;
                }

                var gl = _context.Gl;
                for (var c = 0; c < 4; c++)
                {
                    var alpha = c == 3;
                    var sourceFactor = Factor(target, alpha ? gl.BlendSrcAlpha : gl.BlendSrcRgb, c, source, destination);
                    var destinationFactor = Factor(target, alpha ? gl.BlendDstAlpha : gl.BlendDstRgb, c, source, destination);
                    var (s, d) = (source[c] * sourceFactor, destination[c] * destinationFactor);
                    // EXT_blend_minmax: MIN and MAX ignore the factors.
                    value[c] = (alpha ? gl.BlendEquationAlpha : gl.BlendEquationRgb) switch
                    {
                        GL.FUNC_SUBTRACT => s - d,
                        GL.FUNC_REVERSE_SUBTRACT => d - s,
                        BlendMin => Math.Min(source[c], destination[c]),
                        BlendMax => Math.Max(source[c], destination[c]),
                        _ => s + d,
                    };
                }
            }

            if (floats is not null)
            {
                for (var c = 0; c < 4; c++)
                {
                    if (target.WriteMask[c])
                    {
                        floats[at + c] = target.Image.Store(value[c]);
                    }
                }

                return;
            }

            var color = target.Image.Color!;
            Span<byte> result = stackalloc byte[4];
            for (var c = 0; c < 4; c++)
            {
                result[c] = ToByte(target.Image.IsSrgb && c < 3 ? WebGLImage.LinearToSrgb(value[c]) : value[c]);
            }

            if (target.ColorType != GL.UNSIGNED_BYTE)
            {
                Encode(result, GL.RGBA, target.ColorType);
            }

            for (var c = 0; c < 4; c++)
            {
                if (target.WriteMask[c])
                {
                    color[at + c] = result[c];
                }
            }
        }

        private float Factor(ColorOutput target, int factor, int channel, ReadOnlySpan<float> source, ReadOnlySpan<float> destination)
        {
            var constant = target.BlendConstant;
            return factor switch
            {
                GL.ZERO => 0,
                GL.ONE => 1,
                GL.SRC_COLOR => source[channel],
                GL.ONE_MINUS_SRC_COLOR => 1 - source[channel],
                GL.DST_COLOR => destination[channel],
                GL.ONE_MINUS_DST_COLOR => 1 - destination[channel],
                GL.SRC_ALPHA => source[3],
                GL.ONE_MINUS_SRC_ALPHA => 1 - source[3],
                GL.DST_ALPHA => target.Image.HasAlpha ? destination[3] : 1,
                GL.ONE_MINUS_DST_ALPHA => target.Image.HasAlpha ? 1 - destination[3] : 0,
                GL.CONSTANT_COLOR => constant[channel],
                GL.ONE_MINUS_CONSTANT_COLOR => 1 - constant[channel],
                GL.CONSTANT_ALPHA => constant[3],
                GL.ONE_MINUS_CONSTANT_ALPHA => 1 - constant[3],
                _ => channel == 3 ? 1 : Math.Min(source[3], 1 - (target.Image.HasAlpha ? destination[3] : 1)),
            };
        }

        /// <summary>
        /// Samples a texture unit (OpenGL ES 2.0 §3.7.7 and §3.7.8). In a quad,
        /// the implicit level of detail is log2 of the larger texel-space
        /// length of the coordinate derivatives, plus the bias. A fragment
        /// shaded alone, or a vertex, uses the bias or the explicit level. An
        /// incomplete texture samples as (0, 0, 0, 1).
        /// </summary>
        public void Sample(GlslMachine machine, int unit, bool cube, float s, float t, float r, float lod, bool explicitLod, Span<float> rgba)
        {
            var texture = (uint)unit < (uint)_units2D.Length ? (cube ? _unitsCube[unit] : _units2D[unit]) : null;
            var face = 0;
            if (cube)
            {
                (face, s, t) = CubeFace(s, t, r);
            }

            // Every lane of a quad records its coordinates, so the record order
            // stays the same for the lanes whatever the texture state.
            Span<float> dx = stackalloc float[2];
            Span<float> dy = stackalloc float[2];
            var derivatives = !explicitLod && machine.Quad is not null;
            if (derivatives)
            {
                machine.Quad!.Differentiate([s, t], dx, dy);
            }

            if (texture is null)
            {
                (rgba[0], rgba[1], rgba[2], rgba[3]) = (0, 0, 0, 1);
                return;
            }

            if (!derivatives)
            {
                SampleLevels(texture.Faces[face], texture, s, t, lod, rgba);
                return;
            }

            SampleFootprint(texture, texture.Faces[face], s, t, lod, dx, dy, rgba);
        }

        public void SampleGrad(int unit, bool cube, ReadOnlySpan<float> coordinate, ReadOnlySpan<float> dPdx, ReadOnlySpan<float> dPdy, Span<float> rgba)
        {
            var texture = (uint)unit < (uint)_units2D.Length ? (cube ? _unitsCube[unit] : _units2D[unit]) : null;
            if (texture is null)
            {
                (rgba[0], rgba[1], rgba[2], rgba[3]) = (0, 0, 0, 1);
                return;
            }

            if (!cube)
            {
                SampleFootprint(texture, texture.Faces[0], coordinate[0], coordinate[1], 0, dPdx, dPdy, rgba);
                return;
            }

            var (face, s, t) = CubeFace(coordinate[0], coordinate[1], coordinate[2]);
            Span<float> dx = stackalloc float[2];
            Span<float> dy = stackalloc float[2];
            FaceGradient(face, coordinate, dPdx, dx);
            FaceGradient(face, coordinate, dPdy, dy);
            SampleFootprint(texture, texture.Faces[face], s, t, 0, dx, dy, rgba);
        }

        // The level of detail from the texel-space footprint of a pixel, whose
        // sides are the coordinate differences dx and dy, plus a bias.
        private static void SampleFootprint(WebGLTexture texture, WebGLImage?[] levels, float s, float t, float lod, ReadOnlySpan<float> dx, ReadOnlySpan<float> dy, Span<float> rgba)
        {
            var (width, height) = (levels[0]!.Width, levels[0]!.Height);
            var (px, py) = (MathF.Sqrt(Square(dx[0] * width) + Square(dx[1] * height)), MathF.Sqrt(Square(dy[0] * width) + Square(dy[1] * height)));
            var (pmax, pmin) = (MathF.Max(px, py), MathF.Min(px, py));
            var limit = MathF.Min(texture.MaxAnisotropy, MaxAnisotropy);
            var samples = pmax > 0 && limit >= 2 ? (int)MathF.Min(MathF.Ceiling(pmax / pmin), limit) : 1;
            if (samples <= 1)
            {
                SampleLevels(levels, texture, s, t, lod + MathF.Log2(pmax), rgba);
                return;
            }

            // EXT_texture_filter_anisotropic: N samples spread along the major
            // axis of the footprint, each at the level of its minor axis.
            var (ds, dt) = px >= py ? (dx[0], dx[1]) : (dy[0], dy[1]);
            lod += MathF.Log2(pmax / samples);
            Span<float> sample = stackalloc float[4];
            rgba.Clear();
            for (var i = 1; i <= samples; i++)
            {
                var offset = (float)i / (samples + 1) - 0.5f;
                SampleLevels(levels, texture, s + offset * ds, t + offset * dt, lod, sample);
                for (var c = 0; c < 4; c++)
                {
                    rgba[c] += sample[c] / samples;
                }
            }
        }

        private static void SampleLevels(WebGLImage?[] levels, WebGLTexture texture, float s, float t, float lod, Span<float> rgba)
        {
            var magnify = lod <= (texture.MagFilter == GL.LINEAR && texture.MinFilter is GL.NEAREST_MIPMAP_NEAREST or GL.NEAREST_MIPMAP_LINEAR ? 0.5f : 0);
            var filter = magnify ? texture.MagFilter : texture.MinFilter;
            switch (filter)
            {
                case GL.NEAREST or GL.LINEAR:
                    Filter(levels[0]!, texture, s, t, filter == GL.LINEAR, rgba);
                    return;
                case GL.NEAREST_MIPMAP_NEAREST or GL.LINEAR_MIPMAP_NEAREST:
                    {
                        var level = Math.Clamp((int)MathF.Ceiling(lod + 0.5f) - 1, 0, LastLevel(levels));
                        Filter(levels[level]!, texture, s, t, filter == GL.LINEAR_MIPMAP_NEAREST, rgba);
                        return;
                    }

                default:
                    {
                        var last = LastLevel(levels);
                        var lower = Math.Clamp((int)MathF.Floor(lod), 0, last);
                        var upper = Math.Min(lower + 1, last);
                        var fraction = Math.Clamp(lod - lower, 0, 1);
                        Span<float> second = stackalloc float[4];
                        var linear = filter == GL.LINEAR_MIPMAP_LINEAR;
                        Filter(levels[lower]!, texture, s, t, linear, rgba);
                        Filter(levels[upper]!, texture, s, t, linear, second);
                        for (var c = 0; c < 4; c++)
                        {
                            rgba[c] += (second[c] - rgba[c]) * fraction;
                        }

                        return;
                    }
            }
        }

        private static float Square(float value) => value * value;

        private static int LastLevel(WebGLImage?[] levels)
        {
            var last = 0;
            while (last + 1 < levels.Length && levels[last + 1] is not null)
            {
                last++;
            }

            return last;
        }

        // OpenGL ES 2.0 table 3.21.
        private static (int Face, float S, float T) CubeFace(float rx, float ry, float rz)
        {
            var (ax, ay, az) = (Math.Abs(rx), Math.Abs(ry), Math.Abs(rz));
            var face = ax >= ay && ax >= az ? (rx >= 0 ? 0 : 1) : ay >= az ? (ry >= 0 ? 2 : 3) : (rz >= 0 ? 4 : 5);
            var (sc, tc, ma) = FaceAxes(face, rx, ry, rz);
            return ma == 0 ? (0, 0.5f, 0.5f) : (face, (sc / ma + 1) / 2, (tc / ma + 1) / 2);
        }

        // The sc, tc and ma of table 3.21 for one face, linear in the direction.
        private static (float Sc, float Tc, float Ma) FaceAxes(int face, float rx, float ry, float rz) => face switch
        {
            0 => (-rz, -ry, rx),
            1 => (rz, -ry, -rx),
            2 => (rx, rz, ry),
            3 => (rx, -rz, -ry),
            4 => (rx, -ry, rz),
            _ => (-rx, -ry, -rz),
        };

        // The change of a face's s and t for a change of the direction: the
        // derivative of (sc / ma + 1) / 2.
        private static void FaceGradient(int face, ReadOnlySpan<float> direction, ReadOnlySpan<float> change, Span<float> result)
        {
            var (sc, tc, ma) = FaceAxes(face, direction[0], direction[1], direction[2]);
            var (dsc, dtc, dma) = FaceAxes(face, change[0], change[1], change[2]);
            var scale = ma == 0 ? 0 : 0.5f / (ma * ma);
            result[0] = (dsc * ma - sc * dma) * scale;
            result[1] = (dtc * ma - tc * dma) * scale;
        }

        private static void Filter(WebGLImage image, WebGLTexture texture, float s, float t, bool linear, Span<float> rgba)
        {
            var (width, height) = (image.Width, image.Height);
            if (!linear)
            {
                var (x, y) = (Wrap((int)MathF.Floor(s * width), width, texture.WrapS), Wrap((int)MathF.Floor(t * height), height, texture.WrapT));
                Texel(image, x, y, rgba, 1, true);
                return;
            }

            var (u, v) = (s * width - 0.5f, t * height - 0.5f);
            var (i0, j0) = ((int)MathF.Floor(u), (int)MathF.Floor(v));
            var (alpha, beta) = (u - i0, v - j0);
            var (x0, x1) = (Wrap(i0, width, texture.WrapS), Wrap(i0 + 1, width, texture.WrapS));
            var (y0, y1) = (Wrap(j0, height, texture.WrapT), Wrap(j0 + 1, height, texture.WrapT));
            Texel(image, x0, y0, rgba, (1 - alpha) * (1 - beta), true);
            Texel(image, x1, y0, rgba, alpha * (1 - beta), false);
            Texel(image, x0, y1, rgba, (1 - alpha) * beta, false);
            Texel(image, x1, y1, rgba, alpha * beta, false);
        }

        private static void Texel(WebGLImage image, int x, int y, Span<float> rgba, float weight, bool first)
        {
            // WEBGL_depth_texture: red holds the depth. Green and blue are left
            // to the implementation; they repeat it, as a luminance texture would.
            if (image.Depth is { } depth && image.Color is null)
            {
                var value = depth[y * image.Width + x] * weight;
                for (var c = 0; c < 3; c++)
                {
                    rgba[c] = first ? value : rgba[c] + value;
                }

                rgba[3] = first ? weight : rgba[3] + weight;
                return;
            }

            var at = (y * image.Width + x) * 4;
            if (image.Floats is { } floats)
            {
                for (var c = 0; c < 4; c++)
                {
                    var value = floats[at + c] * weight;
                    rgba[c] = first ? value : rgba[c] + value;
                }

                return;
            }

            // EXT_sRGB §3.7.14: each texel is linearized before filtering.
            var color = image.Color!;
            var srgb = image.IsSrgb;
            for (var c = 0; c < 4; c++)
            {
                var value = (srgb && c < 3 ? WebGLImage.SrgbToLinear[color[at + c]] : color[at + c] / 255f) * weight;
                rgba[c] = first ? value : rgba[c] + value;
            }
        }

        private static int Wrap(int coordinate, int size, int mode)
        {
            switch (mode)
            {
                case GL.REPEAT:
                    return ((coordinate % size) + size) % size;
                case GL.MIRRORED_REPEAT:
                    {
                        var period = 2 * size;
                        var m = ((coordinate % period) + period) % period;
                        return m < size ? m : period - 1 - m;
                    }

                default:
                    return Math.Clamp(coordinate, 0, size - 1);
            }
        }
    }

    private const float MaxPointSize = 64;

    private const int MaxQuadRuns = 4;

    // A triangle shades in parallel bands once it covers this many pixels.
    private const int ParallelPixels = 4096;

    private const int MaxWorkers = 8;
}

/// <summary>A shaded vertex: the clip position, the point size and the varyings.</summary>
internal sealed record WebGLVertex(Vector4 Position, float PointSize, float[] Varyings);
