// SPDX-License-Identifier: Apache-2.0
using System.Runtime.InteropServices;

namespace Starling.Html.WebGL;

internal enum GlslFlow
{
    Next,
    Break,
    Continue,
    Return,
    Discard,
}

internal delegate void GlslOp(GlslMachine machine);

internal delegate GlslFlow GlslStatement(GlslMachine machine);

/// <summary>Samples the texture bound to a texture unit for a shader.</summary>
internal interface IGlslTextures
{
    /// <summary>Writes the RGBA sample to <paramref name="rgba"/>. <paramref name="lod"/>
    /// is an explicit level of detail when <paramref name="explicitLod"/> is
    /// true, else a bias.</summary>
    void Sample(GlslMachine machine, int unit, bool cube, float s, float t, float r, float lod, bool explicitLod, Span<float> rgba);

    /// <summary>Writes the RGBA sample at <paramref name="coordinate"/> (s, t
    /// and, for a cube map, r), with the level of detail from the gradients
    /// <paramref name="dPdx"/> and <paramref name="dPdy"/> of the coordinate
    /// (EXT_shader_texture_lod).</summary>
    void SampleGrad(int unit, bool cube, ReadOnlySpan<float> coordinate, ReadOnlySpan<float> dPdx, ReadOnlySpan<float> dPdy, Span<float> rgba);
}

/// <summary>
/// The four invocations of a 2×2 pixel quad, run one after another. Each run
/// records the values passed to derivative functions and implicit texture
/// lookups, in call order. A run reads its neighbors' records from the run
/// before, so the quad reruns until the records stop changing. Lane =
/// (x &amp; 1) + 2 × (y &amp; 1) in window coordinates, where y points up.
/// </summary>
internal sealed class GlslQuad
{
    private List<float>[] _current = [[], [], [], []];
    private List<float>[] _previous = [[], [], [], []];
    private int _runs;

    public int Lane { get; set; }

    public int Runs => _runs;

    public void Reset() => _runs = 0;

    public void BeginRun()
    {
        if (_runs++ > 0)
        {
            (_previous, _current) = (_current, _previous);
        }

        foreach (var lane in _current)
        {
            lane.Clear();
        }
    }

    /// <summary>True when the last run recorded what the run before it did.</summary>
    public bool Stable()
    {
        if (_runs < 2)
        {
            return false;
        }

        for (var lane = 0; lane < 4; lane++)
        {
            if (!CollectionsMarshal.AsSpan(_previous[lane]).SequenceEqual(CollectionsMarshal.AsSpan(_current[lane])))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Records <paramref name="values"/> for this lane and writes the
    /// differences across the quad's row and column, from the previous run.
    /// A difference is zero in the first run and where a lane did not reach
    /// the call, such as after <c>discard</c>.</summary>
    public void Differentiate(ReadOnlySpan<float> values, Span<float> dx, Span<float> dy)
    {
        var record = _current[Lane];
        var at = record.Count;
        foreach (var value in values)
        {
            record.Add(value);
        }

        var (row, column) = (Lane & 2, Lane & 1);
        for (var k = 0; k < values.Length; k++)
        {
            dx[k] = _runs > 1 ? Difference(_previous[row + 1], _previous[row], at + k) : 0;
            dy[k] = _runs > 1 ? Difference(_previous[column + 2], _previous[column], at + k) : 0;
        }
    }

    private static float Difference(List<float> to, List<float> from, int index) =>
        index < to.Count && index < from.Count ? to[index] - from[index] : 0;
}

/// <summary>One shader invocation's state. Every variable, temporary and
/// constant has a fixed slot in <see cref="M"/>: GLSL ES 1.00 forbids
/// recursion, so no function needs two frames at once.</summary>
internal sealed class GlslMachine(float[] memory)
{
    public float[] M { get; set; } = memory;

    public IGlslTextures? Textures { get; set; }

    /// <summary>The quad this fragment shader invocation belongs to, or null
    /// when it runs alone and derivatives are zero.</summary>
    public GlslQuad? Quad { get; set; }

    public bool Discarded { get; set; }

    /// <summary>Counts loop iterations of one invocation, to stop a shader
    /// that never ends.</summary>
    public int Iterations { get; set; }
}

/// <summary>A variable of a shader's interface: an attribute, a uniform or a varying.</summary>
internal sealed record GlslVariable(string Name, GlslType Type, int Offset)
{
    /// <summary>True when code reachable from <c>main</c> can read it.</summary>
    public bool Used { get; set; }

    public bool Invariant { get; set; }
}

/// <summary>A compiled shader.</summary>
internal sealed class GlslShader
{
    public required bool Fragment { get; init; }

    public required float[] Memory { get; init; }

    /// <summary>The slot ranges of the variables an invocation can write. Each
    /// invocation restores them from <see cref="Memory"/>; every other slot
    /// holds a constant, a uniform or a temporary that its expression writes
    /// before it is read.</summary>
    public required (int Offset, int Slots)[] Writable { get; init; }

    public required GlslStatement Main { get; init; }

    public required IReadOnlyList<GlslVariable> Attributes { get; init; }

    public required IReadOnlyList<GlslVariable> Uniforms { get; init; }

    public required IReadOnlyList<GlslVariable> Varyings { get; init; }

    /// <summary>Slot of gl_Position (vertex) or gl_FragColor (fragment).</summary>
    public required int Output { get; init; }

    /// <summary>Slot of gl_PointSize (vertex) or gl_FragCoord (fragment).</summary>
    public required int Special { get; init; }

    /// <summary>Slot of gl_FrontFacing, fragment only.</summary>
    public int FrontFacing { get; init; } = -1;

    /// <summary>Slot of gl_PointCoord, fragment only.</summary>
    public int PointCoord { get; init; } = -1;

    /// <summary>Slot of EXT_frag_depth's gl_FragDepthEXT, or -1 when the
    /// fragment shader does not enable the extension.</summary>
    public int FragDepth { get; init; } = -1;

    /// <summary>True when the fragment shader enables GL_EXT_draw_buffers, so
    /// gl_FragColor goes to every draw buffer (WEBGL_draw_buffers).</summary>
    public bool DrawBuffers { get; init; }

    /// <summary>True when the fragment shader writes gl_FragData, so draw
    /// buffer i takes gl_FragData[i].</summary>
    public bool WritesFragData { get; init; }

    /// <summary>Slot of gl_DepthRange, or -1 when the shader does not read it.</summary>
    public int DepthRange { get; init; } = -1;

    /// <summary>True when the shader may call a texture function.</summary>
    public bool Samples { get; init; }

    /// <summary>True when the fragment shader reads screen-space derivatives,
    /// directly or through an implicit texture level of detail.</summary>
    public bool Derivatives { get; init; }

    public bool PositionInvariant { get; init; }
}

/// <summary>An active uniform of a linked program, or one element of a uniform array.</summary>
internal sealed record GlslUniform(string Name, GlslType Type, int Size)
{
    /// <summary>Offsets in the vertex and fragment memory, -1 when that stage does not have it.</summary>
    public required int VertexOffset { get; init; }

    public required int FragmentOffset { get; init; }

    /// <summary>Offset of the value in <see cref="GlslProgram.Uniforms"/>.</summary>
    public required int ValueOffset { get; init; }

    /// <summary>The element type: the type of one element of an array.</summary>
    public GlslType ElementType => Type.IsArray ? Type.Element! : Type;
}

/// <summary>A linked program: the stages, their interfaces and the uniform values.</summary>
internal sealed class GlslProgram
{
    public required GlslShader Vertex { get; init; }

    public required GlslShader Fragment { get; init; }

    /// <summary>Attributes the vertex stage uses, with the location of each.</summary>
    public required IReadOnlyList<(GlslVariable Variable, int Location)> Attributes { get; init; }

    /// <summary>Varyings both stages declare: the vertex and fragment slot and the slot count.</summary>
    public required IReadOnlyList<(int VertexOffset, int FragmentOffset, int Slots)> Varyings { get; init; }

    public required IReadOnlyList<GlslUniform> ActiveUniforms { get; init; }

    public required float[] Uniforms { get; init; }

    /// <summary>The active uniform that holds <paramref name="name"/>, and the array
    /// element it names, or null.</summary>
    public (GlslUniform Uniform, int Index)? FindUniform(string name)
    {
        var index = 0;
        var baseName = name;
        if (name.EndsWith(']'))
        {
            var open = name.LastIndexOf('[');
            if (open <= 0 || !int.TryParse(name.AsSpan(open + 1, name.Length - open - 2), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out index))
            {
                return null;
            }

            baseName = name[..open];
        }

        foreach (var uniform in ActiveUniforms)
        {
            var uniformBase = uniform.Type.IsArray ? uniform.Name[..^3] : uniform.Name;
            if (uniformBase == baseName && (uniform.Type.IsArray ? index < uniform.Size : index == 0 && baseName == name))
            {
                return (uniform, index);
            }

            if (uniform.Type.IsArray && uniform.Name == name)
            {
                return (uniform, 0);
            }
        }

        return null;
    }
}
