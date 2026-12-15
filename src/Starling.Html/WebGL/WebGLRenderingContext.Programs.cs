// SPDX-License-Identifier: Apache-2.0
using System.Text;

namespace Starling.Html.WebGL;

public sealed partial class WebGLRenderingContext
{
    public WebGLShader? CreateShader(int type)
    {
        if (type is not (GL.VERTEX_SHADER or GL.FRAGMENT_SHADER))
        {
            Error(GL.INVALID_ENUM);
            return null;
        }

        return new WebGLShader(this, type);
    }

    public void ShaderSource(WebGLShader shader, string source)
    {
        if (Live(shader))
        {
            shader.Source = source;
        }
    }

    public string? GetShaderSource(WebGLShader shader) => Live(shader) ? shader.Source : null;

    public void CompileShader(WebGLShader shader)
    {
        if (!Live(shader))
        {
            return;
        }

        shader.Compiled = GlslCompiler.Compile(shader.Source, shader.Type == GL.FRAGMENT_SHADER, _shaderExtensions, out var log);
        shader.CompileStatus = shader.Compiled is not null;
        shader.InfoLog = log;
    }

    public object? GetShaderParameter(WebGLShader shader, int pname)
    {
        if (!Live(shader))
        {
            return null;
        }

        switch (pname)
        {
            case GL.SHADER_TYPE:
                return shader.Type;
            case GL.DELETE_STATUS:
                return shader.Deleted;
            case GL.COMPILE_STATUS:
                return shader.CompileStatus;
            // KHR_parallel_shader_compile: compileShader finishes before it
            // returns, so the result is always available.
            case GLExt.COMPLETION_STATUS_KHR when _parallelShaderCompile is not null:
                return true;
            default:
                Error(GL.INVALID_ENUM);
                return null;
        }
    }

    public string? GetShaderInfoLog(WebGLShader shader) => Live(shader) ? shader.InfoLog : null;

    /// <summary>The precision of the IEEE single-precision float or 32-bit
    /// integer every shader computes with, whatever the qualifier.</summary>
    public WebGLShaderPrecisionFormat? GetShaderPrecisionFormat(int shadertype, int precisiontype)
    {
        if (shadertype is not (GL.VERTEX_SHADER or GL.FRAGMENT_SHADER))
        {
            Error(GL.INVALID_ENUM);
            return null;
        }

        return precisiontype switch
        {
            GL.LOW_FLOAT or GL.MEDIUM_FLOAT or GL.HIGH_FLOAT => new WebGLShaderPrecisionFormat(127, 127, 23),
            GL.LOW_INT or GL.MEDIUM_INT or GL.HIGH_INT => new WebGLShaderPrecisionFormat(24, 24, 0),
            _ => InvalidPrecision(),
        };

        WebGLShaderPrecisionFormat? InvalidPrecision()
        {
            Error(GL.INVALID_ENUM);
            return null;
        }
    }

    public void DeleteShader(WebGLShader? shader)
    {
        if (Owns(shader) && shader is not null)
        {
            shader.Deleted = true;
        }
    }

    public bool IsShader(WebGLShader? shader) => shader is { Deleted: false } && ReferenceEquals(shader.Context, this);

    public WebGLProgram CreateProgram() => new(this);

    public void AttachShader(WebGLProgram program, WebGLShader shader)
    {
        if (!Live(program) || !Live(shader))
        {
            return;
        }

        var slot = shader.Type == GL.VERTEX_SHADER ? program.VertexShader : program.FragmentShader;
        if (slot is not null)
        {
            Error(GL.INVALID_OPERATION);
            return;
        }

        if (shader.Type == GL.VERTEX_SHADER)
        {
            program.VertexShader = shader;
        }
        else
        {
            program.FragmentShader = shader;
        }

        shader.Attachments++;
    }

    public void DetachShader(WebGLProgram program, WebGLShader shader)
    {
        if (!Live(program) || !Owns(shader))
        {
            return;
        }

        if (program.VertexShader == shader)
        {
            program.VertexShader = null;
        }
        else if (program.FragmentShader == shader)
        {
            program.FragmentShader = null;
        }
        else
        {
            Error(GL.INVALID_OPERATION);
            return;
        }

        shader.Attachments--;
    }

    public WebGLShader[]? GetAttachedShaders(WebGLProgram program)
    {
        if (!Live(program))
        {
            return null;
        }

        return new[] { program.VertexShader, program.FragmentShader }.OfType<WebGLShader>().ToArray();
    }

    public void BindAttribLocation(WebGLProgram program, int index, string name)
    {
        if (!Live(program))
        {
            return;
        }

        if ((uint)index >= GlslLimits.MaxVertexAttribs || name.Length > 256)
        {
            Error(GL.INVALID_VALUE);
            return;
        }

        if (name.StartsWith("gl_", StringComparison.Ordinal) || name.StartsWith("webgl_", StringComparison.Ordinal) || name.StartsWith("_webgl_", StringComparison.Ordinal))
        {
            Error(GL.INVALID_OPERATION);
            return;
        }

        program.AttributeBindings[name] = index;
    }

    public void DeleteProgram(WebGLProgram? program)
    {
        if (Owns(program) && program is not null)
        {
            program.Deleted = true;
        }
    }

    public bool IsProgram(WebGLProgram? program) => program is { Deleted: false } && ReferenceEquals(program.Context, this);

    public void UseProgram(WebGLProgram? program)
    {
        if (!Live(program))
        {
            return;
        }

        if (program is { LinkStatus: false })
        {
            Error(GL.INVALID_OPERATION);
            return;
        }

        _program = program;
    }

    public void ValidateProgram(WebGLProgram program)
    {
        if (Live(program))
        {
            program.ValidateStatus = program.LinkStatus;
        }
    }

    public string? GetProgramInfoLog(WebGLProgram program) => Live(program) ? program.InfoLog : null;

    public object? GetProgramParameter(WebGLProgram program, int pname)
    {
        if (!Live(program))
        {
            return null;
        }

        switch (pname)
        {
            case GL.DELETE_STATUS:
                return program.Deleted;
            case GL.LINK_STATUS:
                return program.LinkStatus;
            // KHR_parallel_shader_compile: linkProgram finishes before it returns.
            case GLExt.COMPLETION_STATUS_KHR when _parallelShaderCompile is not null:
                return true;
            case GL.VALIDATE_STATUS:
                return program.ValidateStatus;
            case GL.ATTACHED_SHADERS:
                return (program.VertexShader is null ? 0 : 1) + (program.FragmentShader is null ? 0 : 1);
            case GL.ACTIVE_ATTRIBUTES:
                return program.Linked?.Attributes.Count ?? 0;
            case GL.ACTIVE_UNIFORMS:
                return program.Linked?.ActiveUniforms.Count ?? 0;
            default:
                Error(GL.INVALID_ENUM);
                return null;
        }
    }

    public WebGLActiveInfo? GetActiveAttrib(WebGLProgram program, int index)
    {
        if (!Live(program))
        {
            return null;
        }

        if (program.Linked is not { } linked || (uint)index >= linked.Attributes.Count)
        {
            Error(GL.INVALID_VALUE);
            return null;
        }

        var variable = linked.Attributes[index].Variable;
        return new WebGLActiveInfo(1, TypeEnum(variable.Type), variable.Name);
    }

    public WebGLActiveInfo? GetActiveUniform(WebGLProgram program, int index)
    {
        if (!Live(program))
        {
            return null;
        }

        if (program.Linked is not { } linked || (uint)index >= linked.ActiveUniforms.Count)
        {
            Error(GL.INVALID_VALUE);
            return null;
        }

        var uniform = linked.ActiveUniforms[index];
        return new WebGLActiveInfo(uniform.Size, TypeEnum(uniform.ElementType), uniform.Name);
    }

    public int GetAttribLocation(WebGLProgram program, string name)
    {
        if (!Live(program))
        {
            return -1;
        }

        if (!program.LinkStatus)
        {
            Error(GL.INVALID_OPERATION);
            return -1;
        }

        foreach (var (variable, location) in program.Linked!.Attributes)
        {
            if (variable.Name == name)
            {
                return location;
            }
        }

        return -1;
    }

    public WebGLUniformLocation? GetUniformLocation(WebGLProgram program, string name)
    {
        if (!Live(program))
        {
            return null;
        }

        if (!program.LinkStatus)
        {
            Error(GL.INVALID_OPERATION);
            return null;
        }

        return program.Linked!.FindUniform(name) is var (uniform, index)
            ? new WebGLUniformLocation(program, program.Generation, uniform, index)
            : null;
    }

    private static int TypeEnum(GlslType type) => type.Kind switch
    {
        GlslKind.Sampler2D => GL.SAMPLER_2D,
        GlslKind.SamplerCube => GL.SAMPLER_CUBE,
        GlslKind.Int => type.Rows switch { 1 => GL.INT, 2 => GL.INT_VEC2, 3 => GL.INT_VEC3, _ => GL.INT_VEC4 },
        GlslKind.Bool => type.Rows switch { 1 => GL.BOOL, 2 => GL.BOOL_VEC2, 3 => GL.BOOL_VEC3, _ => GL.BOOL_VEC4 },
        _ when type.IsMatrix => type.Rows switch { 2 => GL.FLOAT_MAT2, 3 => GL.FLOAT_MAT3, _ => GL.FLOAT_MAT4 },
        _ => type.Rows switch { 1 => GL.FLOAT, 2 => GL.FLOAT_VEC2, 3 => GL.FLOAT_VEC3, _ => GL.FLOAT_VEC4 },
    };

    // OpenGL ES 2.0 §2.10.3 and GLSL ES 1.00 §4.3: linking matches the
    // varyings and uniforms of the two stages and places the attributes.
    public void LinkProgram(WebGLProgram program)
    {
        if (!Live(program))
        {
            return;
        }

        program.Generation++;
        var log = new StringBuilder();
        var linked = Link(program, log);
        program.LinkStatus = linked is not null;
        program.InfoLog = log.ToString();
        if (linked is not null)
        {
            program.Linked = linked;
        }
        else
        {
            program.Linked = null;
        }
    }

    private static GlslProgram? Link(WebGLProgram program, StringBuilder log)
    {
        if (program.VertexShader?.Compiled is not { } vertex || program.FragmentShader?.Compiled is not { } fragment)
        {
            log.Append("A program needs a compiled vertex shader and a compiled fragment shader.");
            return null;
        }

        var varyings = new List<(int, int, int)>();
        var varyingVectors = 0;
        foreach (var varying in fragment.Varyings)
        {
            var source = vertex.Varyings.FirstOrDefault(v => v.Name == varying.Name);
            if (source is null)
            {
                if (varying.Used)
                {
                    log.Append($"Varying '{varying.Name}' is not declared in the vertex shader.");
                    return null;
                }

                continue;
            }

            if (!source.Type.Equals(varying.Type))
            {
                log.Append($"Varying '{varying.Name}' has different types in the two shaders.");
                return null;
            }

            varyings.Add((source.Offset, varying.Offset, varying.Type.Slots));
            varyingVectors += Vectors(varying.Type);
        }

        if (varyingVectors > GlslLimits.MaxVaryingVectors)
        {
            log.Append("The varyings need more than the available varying vectors.");
            return null;
        }

        var attributes = new List<(GlslVariable, int)>();
        var taken = new bool[GlslLimits.MaxVertexAttribs];
        var active = vertex.Attributes.Where(static a => a.Used).ToList();
        foreach (var attribute in active.Where(a => program.AttributeBindings.ContainsKey(a.Name)))
        {
            var location = program.AttributeBindings[attribute.Name];
            if (!Take(taken, location, attribute.Type.Columns))
            {
                log.Append($"Attribute '{attribute.Name}' does not fit at location {location}.");
                return null;
            }

            attributes.Add((attribute, location));
        }

        foreach (var attribute in active.Where(a => !program.AttributeBindings.ContainsKey(a.Name)))
        {
            var location = Enumerable.Range(0, taken.Length).FirstOrDefault(l => Take(taken, l, attribute.Type.Columns), -1);
            if (location < 0)
            {
                log.Append("The attributes need more than the available locations.");
                return null;
            }

            attributes.Add((attribute, location));
        }

        attributes.Sort(static (a, b) => a.Item2.CompareTo(b.Item2));
        var uniforms = new List<GlslUniform>();
        var valueSlots = 0;
        var vertexLeaves = Leaves(vertex.Uniforms);
        var fragmentLeaves = Leaves(fragment.Uniforms);
        foreach (var (name, (type, _, _)) in vertexLeaves)
        {
            if (fragmentLeaves.TryGetValue(name, out var other) && !other.Type.Equals(type))
            {
                log.Append($"Uniform '{name}' has different types in the two shaders.");
                return null;
            }
        }

        if (vertex.Uniforms.Sum(static u => Vectors(u.Type)) > GlslLimits.MaxVertexUniformVectors
            || fragment.Uniforms.Sum(static u => Vectors(u.Type)) > GlslLimits.MaxFragmentUniformVectors)
        {
            log.Append("The uniforms need more than the available uniform vectors.");
            return null;
        }

        foreach (var name in vertexLeaves.Keys.Concat(fragmentLeaves.Keys).Distinct())
        {
            var inVertex = vertexLeaves.TryGetValue(name, out var v) && v.Used;
            var inFragment = fragmentLeaves.TryGetValue(name, out var f) && f.Used;
            if (!inVertex && !inFragment)
            {
                continue;
            }

            var type = inVertex ? v.Type : f.Type;
            uniforms.Add(new GlslUniform(name, type, type.IsArray ? type.ArrayLength : 1)
            {
                VertexOffset = vertexLeaves.ContainsKey(name) ? v.Offset : -1,
                FragmentOffset = fragmentLeaves.ContainsKey(name) ? f.Offset : -1,
                ValueOffset = valueSlots,
            });
            valueSlots += type.Slots;
        }

        return new GlslProgram
        {
            Vertex = vertex,
            Fragment = fragment,
            Attributes = attributes,
            Varyings = varyings,
            ActiveUniforms = uniforms,
            Uniforms = new float[valueSlots],
        };
    }

    private static bool Take(bool[] taken, int location, int count)
    {
        if (location < 0 || location + count > taken.Length || taken.AsSpan(location, count).Contains(true))
        {
            return false;
        }

        taken.AsSpan(location, count).Fill(true);
        return true;
    }

    private static int Vectors(GlslType type) => type.IsArray ? type.ArrayLength * Vectors(type.Element!)
        : type.Kind == GlslKind.Struct ? type.Struct!.Fields.Sum(static f => Vectors(f.Type))
        : type.Columns;

    // OpenGL ES 2.0 §2.10.4: each basic-typed
    // uniform, array of one, or member of a structure is a separate active
    // uniform. An array of basic types is one uniform named with [0].
    private static Dictionary<string, (GlslType Type, int Offset, bool Used)> Leaves(IReadOnlyList<GlslVariable> variables)
    {
        var leaves = new Dictionary<string, (GlslType, int, bool)>(StringComparer.Ordinal);

        void Add(string name, GlslType type, int offset, bool used)
        {
            if (type.IsArray && type.Element!.Kind == GlslKind.Struct)
            {
                for (var i = 0; i < type.ArrayLength; i++)
                {
                    Add($"{name}[{i}]", type.Element, offset + i * type.Element.Slots, used);
                }
            }
            else if (type.IsArray)
            {
                leaves[name + "[0]"] = (type, offset, used);
            }
            else if (type.Kind == GlslKind.Struct)
            {
                foreach (var field in type.Struct!.Fields)
                {
                    Add(name + "." + field.Name, field.Type, offset + field.Offset, used);
                }
            }
            else
            {
                leaves[name] = (type, offset, used);
            }
        }

        foreach (var variable in variables)
        {
            Add(variable.Name, variable.Type, variable.Offset, variable.Used);
        }

        return leaves;
    }

    /// <summary><c>uniform*</c>: writes <paramref name="values"/> to the
    /// uniform, <paramref name="components"/> per element. <paramref name="vector"/>
    /// is true for the <c>v</c> forms, which may set several array elements.</summary>
    public void Uniform(WebGLUniformLocation? location, bool integer, int components, ReadOnlySpan<float> values, bool vector)
    {
        if (!UniformTarget(location, out var program) || location is null)
        {
            return;
        }

        var element = location.Uniform.ElementType;
        var fits = integer
            ? element.Kind is GlslKind.Int or GlslKind.Bool or GlslKind.Sampler2D or GlslKind.SamplerCube && element.Rows == components && !element.IsMatrix
            : element.Kind is GlslKind.Float or GlslKind.Bool && !element.IsMatrix && element.Rows == components;
        if (!fits)
        {
            Error(GL.INVALID_OPERATION);
            return;
        }

        WriteUniform(program, location, components, values, vector, sampler: element.IsSampler);
    }

    public void Uniform1f(WebGLUniformLocation? location, float x) => Uniform(location, false, 1, [x], vector: false);

    public void Uniform2f(WebGLUniformLocation? location, float x, float y) => Uniform(location, false, 2, [x, y], vector: false);

    public void Uniform3f(WebGLUniformLocation? location, float x, float y, float z) => Uniform(location, false, 3, [x, y, z], vector: false);

    public void Uniform4f(WebGLUniformLocation? location, float x, float y, float z, float w) => Uniform(location, false, 4, [x, y, z, w], vector: false);

    public void Uniform1i(WebGLUniformLocation? location, int x) => Uniform(location, true, 1, [x], vector: false);

    public void Uniform2i(WebGLUniformLocation? location, int x, int y) => Uniform(location, true, 2, [x, y], vector: false);

    public void Uniform3i(WebGLUniformLocation? location, int x, int y, int z) => Uniform(location, true, 3, [x, y, z], vector: false);

    public void Uniform4i(WebGLUniformLocation? location, int x, int y, int z, int w) => Uniform(location, true, 4, [x, y, z, w], vector: false);

    public void UniformMatrix(WebGLUniformLocation? location, bool transpose, int size, ReadOnlySpan<float> values)
    {
        if (!UniformTarget(location, out var program) || location is null)
        {
            return;
        }

        if (!location.Uniform.ElementType.IsMatrix || location.Uniform.ElementType.Rows != size)
        {
            Error(GL.INVALID_OPERATION);
            return;
        }

        // WebGL 1.0 §5.14.10: transpose must be false.
        if (transpose)
        {
            Error(GL.INVALID_VALUE);
            return;
        }

        WriteUniform(program, location, size * size, values, vector: true, sampler: false);
    }

    private bool UniformTarget(WebGLUniformLocation? location, out GlslProgram program)
    {
        program = null!;
        if (location is null)
        {
            return false;
        }

        if (!ReferenceEquals(location.Program.Context, this) || _program is null || location.Program != _program
            || location.Generation != _program.Generation || _program.Linked is null)
        {
            Error(GL.INVALID_OPERATION);
            return false;
        }

        program = _program.Linked;
        return true;
    }

    private void WriteUniform(GlslProgram program, WebGLUniformLocation location, int components, ReadOnlySpan<float> values, bool vector, bool sampler)
    {
        if (values.Length == 0 || values.Length % components != 0)
        {
            Error(GL.INVALID_VALUE);
            return;
        }

        var uniform = location.Uniform;
        var elements = values.Length / components;
        if (elements > 1 && !uniform.Type.IsArray)
        {
            Error(GL.INVALID_OPERATION);
            return;
        }

        if (sampler)
        {
            foreach (var value in values)
            {
                if (value < 0 || value >= GlslLimits.MaxCombinedTextureImageUnits)
                {
                    Error(GL.INVALID_VALUE);
                    return;
                }
            }
        }

        elements = Math.Min(elements, uniform.Size - location.ArrayIndex);
        var target = program.Uniforms.AsSpan(uniform.ValueOffset + location.ArrayIndex * components, elements * components);
        var integer = uniform.ElementType.Kind is GlslKind.Int or GlslKind.Sampler2D or GlslKind.SamplerCube;
        var boolean = uniform.ElementType.Kind == GlslKind.Bool;
        for (var i = 0; i < target.Length; i++)
        {
            target[i] = boolean ? (values[i] != 0 ? 1 : 0) : integer ? MathF.Truncate(values[i]) : values[i];
        }
    }

    /// <summary><c>getUniform</c>: a float, int or bool for a scalar, an array of
    /// those for a vector or matrix.</summary>
    public object? GetUniform(WebGLProgram program, WebGLUniformLocation location)
    {
        if (!Live(program) || !Owns(location.Program))
        {
            return null;
        }

        if (!program.LinkStatus || location.Program != program || location.Generation != program.Generation)
        {
            Error(GL.INVALID_OPERATION);
            return null;
        }

        var uniform = location.Uniform;
        var element = uniform.ElementType;
        var values = program.Linked!.Uniforms.AsSpan(uniform.ValueOffset + location.ArrayIndex * element.Slots, element.Slots);
        return element.Kind switch
        {
            GlslKind.Bool when element.Slots == 1 => values[0] != 0,
            GlslKind.Bool => values.ToArray().Select(static v => v != 0).ToArray(),
            GlslKind.Int when element.Slots == 1 => (int)values[0],
            GlslKind.Sampler2D or GlslKind.SamplerCube => (int)values[0],
            GlslKind.Int => values.ToArray().Select(static v => (int)v).ToArray(),
            _ when element.Slots == 1 => (double)values[0],
            _ => values.ToArray(),
        };
    }
}
