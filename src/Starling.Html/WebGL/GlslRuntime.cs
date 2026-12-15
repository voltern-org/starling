// SPDX-License-Identifier: Apache-2.0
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
}

/// <summary>One shader invocation's state. Every variable, temporary and
/// constant has a fixed slot in <see cref="M"/>: GLSL ES 1.00 forbids
/// recursion, so no function needs two frames at once.</summary>
internal sealed class GlslMachine(float[] memory)
{
    public float[] M { get; set; } = memory;

    public IGlslTextures? Textures { get; set; }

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

    /// <summary>Slot of gl_DepthRange, or -1 when the shader does not read it.</summary>
    public int DepthRange { get; init; } = -1;

    /// <summary>True when the shader may call a texture function.</summary>
    public bool Samples { get; init; }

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
