// SPDX-License-Identifier: Apache-2.0
namespace Starling.Html.WebGL;

internal sealed partial class GlslCompiler
{
    // GLSL ES 1.00 §8: the built-in functions. Gives null when no overload
    // of a built-in matches.
    private Expr? Builtin(string name, List<Expr> arguments, int line)
    {
        var a = arguments.ToArray();
        return name switch
        {
            "radians" => Gen1(a, static x => x * (MathF.PI / 180)),
            "degrees" => Gen1(a, static x => x * (180 / MathF.PI)),
            "sin" => Gen1(a, MathF.Sin),
            "cos" => Gen1(a, MathF.Cos),
            "tan" => Gen1(a, MathF.Tan),
            "asin" => Gen1(a, MathF.Asin),
            "acos" => Gen1(a, MathF.Acos),
            "atan" => a.Length == 1 ? Gen1(a, MathF.Atan) : Gen2(a, MathF.Atan2, scalarSecond: false),
            "pow" => Gen2(a, MathF.Pow, scalarSecond: false),
            "exp" => Gen1(a, MathF.Exp),
            "log" => Gen1(a, MathF.Log),
            "exp2" => Gen1(a, static x => MathF.Pow(2, x)),
            "log2" => Gen1(a, MathF.Log2),
            "sqrt" => Gen1(a, MathF.Sqrt),
            "inversesqrt" => Gen1(a, static x => 1 / MathF.Sqrt(x)),
            "abs" => Gen1(a, MathF.Abs),
            "sign" => Gen1(a, static x => x > 0 ? 1 : x < 0 ? -1 : 0),
            "floor" => Gen1(a, MathF.Floor),
            "ceil" => Gen1(a, MathF.Ceiling),
            "fract" => Gen1(a, static x => x - MathF.Floor(x)),
            "mod" => Gen2(a, static (x, y) => x - y * MathF.Floor(x / y), scalarSecond: true),
            "min" => Gen2(a, MathF.Min, scalarSecond: true),
            "max" => Gen2(a, MathF.Max, scalarSecond: true),
            "step" => Step(a),
            "clamp" => Gen3(a, static (x, lo, hi) => MathF.Min(MathF.Max(x, lo), hi), scalarFirst: false, scalarRest: true),
            "mix" => Gen3(a, static (x, y, t) => x * (1 - t) + y * t, scalarFirst: false, scalarRest: false, scalarLast: true),
            "smoothstep" => Gen3(a, static (e0, e1, x) =>
            {
                var t = Math.Clamp((x - e0) / (e1 - e0), 0, 1);
                return t * t * (3 - 2 * t);
            }, scalarFirst: true, scalarRest: false),
            "length" => a.Length == 1 && IsGenFloat(a[0].Type) ? Reduce(a, GlslType.Float, static (M, o, n, t) => M[t] = Length(M, o[0], n)) : null,
            "distance" => SameGen(a, 2) ? Reduce(a, GlslType.Float, static (M, o, n, t) =>
            {
                var sum = 0f;
                for (var k = 0; k < n; k++)
                {
                    var d = M[o[0] + k] - M[o[1] + k];
                    sum += d * d;
                }

                M[t] = MathF.Sqrt(sum);
            }) : null,
            "dot" => SameGen(a, 2) ? Reduce(a, GlslType.Float, static (M, o, n, t) => M[t] = Dot(M, o[0], o[1], n)) : null,
            "cross" => a.Length == 2 && a[0].Type.Equals(GlslType.Vec3) && a[1].Type.Equals(GlslType.Vec3) ? Reduce(a, GlslType.Vec3, static (M, o, n, t) =>
            {
                var (x0, y0, z0) = (M[o[0]], M[o[0] + 1], M[o[0] + 2]);
                var (x1, y1, z1) = (M[o[1]], M[o[1] + 1], M[o[1] + 2]);
                (M[t], M[t + 1], M[t + 2]) = (y0 * z1 - z0 * y1, z0 * x1 - x0 * z1, x0 * y1 - y0 * x1);
            }) : null,
            "normalize" => a.Length == 1 && IsGenFloat(a[0].Type) ? Reduce(a, a[0].Type, static (M, o, n, t) =>
            {
                var length = Length(M, o[0], n);
                for (var k = 0; k < n; k++)
                {
                    M[t + k] = M[o[0] + k] / length;
                }
            }) : null,
            "faceforward" => SameGen(a, 3) ? Reduce(a, a[0].Type, static (M, o, n, t) =>
            {
                var sign = Dot(M, o[2], o[1], n) < 0 ? 1 : -1;
                for (var k = 0; k < n; k++)
                {
                    M[t + k] = sign * M[o[0] + k];
                }
            }) : null,
            "reflect" => SameGen(a, 2) ? Reduce(a, a[0].Type, static (M, o, n, t) =>
            {
                var d = Dot(M, o[1], o[0], n);
                for (var k = 0; k < n; k++)
                {
                    M[t + k] = M[o[0] + k] - 2 * d * M[o[1] + k];
                }
            }) : null,
            "refract" => a.Length == 3 && IsGenFloat(a[0].Type) && a[1].Type.Equals(a[0].Type) && a[2].Type.Equals(GlslType.Float) ? Reduce(a, a[0].Type, static (M, o, n, t) =>
            {
                var (d, eta) = (Dot(M, o[1], o[0], n), M[o[2]]);
                var k = 1 - eta * eta * (1 - d * d);
                for (var i = 0; i < n; i++)
                {
                    M[t + i] = k < 0 ? 0 : eta * M[o[0] + i] - (eta * d + MathF.Sqrt(k)) * M[o[1] + i];
                }
            }) : null,
            "matrixCompMult" => a.Length == 2 && a[0].Type.IsMatrix && a[0].Type.Equals(a[1].Type) ? Componentwise(a[0].Type, a, static (x, y) => x * y) : null,
            "lessThan" => Compare(a, static (x, y) => x < y ? 1 : 0, numericOnly: true),
            "lessThanEqual" => Compare(a, static (x, y) => x <= y ? 1 : 0, numericOnly: true),
            "greaterThan" => Compare(a, static (x, y) => x > y ? 1 : 0, numericOnly: true),
            "greaterThanEqual" => Compare(a, static (x, y) => x >= y ? 1 : 0, numericOnly: true),
            "equal" => Compare(a, static (x, y) => x == y ? 1 : 0, numericOnly: false),
            "notEqual" => Compare(a, static (x, y) => x != y ? 1 : 0, numericOnly: false),
            "any" => IsBoolVector(a) ? Reduce(a, GlslType.Bool, static (M, o, n, t) =>
            {
                var any = false;
                for (var k = 0; k < n; k++)
                {
                    any |= M[o[0] + k] != 0;
                }

                M[t] = any ? 1 : 0;
            }) : null,
            "all" => IsBoolVector(a) ? Reduce(a, GlslType.Bool, static (M, o, n, t) =>
            {
                var all = true;
                for (var k = 0; k < n; k++)
                {
                    all &= M[o[0] + k] != 0;
                }

                M[t] = all ? 1 : 0;
            }) : null,
            "not" => IsBoolVector(a) ? Componentwise(a[0].Type, a, static x => x == 0 ? 1 : 0) : null,
            "dFdx" or "dFdy" or "fwidth" when _fragment && _extensions.Contains("GL_OES_standard_derivatives") => Derivative(a, name),
            "texture2D" => TextureCall(a, line, GlslType.Sampler2D, coordinates: 2, lod: LodArgument.Bias),
            "texture2DProj" => TextureCall(a, line, GlslType.Sampler2D, coordinates: a.Length > 1 && a[1].Type.Equals(GlslType.Vec4) ? 4 : 3, lod: LodArgument.Bias),
            "texture2DLod" => TextureCall(a, line, GlslType.Sampler2D, coordinates: 2, lod: LodArgument.Explicit),
            "texture2DProjLod" => TextureCall(a, line, GlslType.Sampler2D, coordinates: a.Length > 1 && a[1].Type.Equals(GlslType.Vec4) ? 4 : 3, lod: LodArgument.Explicit),
            "textureCube" => TextureCall(a, line, GlslType.SamplerCube, coordinates: 3, lod: LodArgument.Bias),
            "textureCubeLod" => TextureCall(a, line, GlslType.SamplerCube, coordinates: 3, lod: LodArgument.Explicit),
            "texture2DLodEXT" when TextureLod => TextureCall(a, line, GlslType.Sampler2D, coordinates: 2, lod: LodArgument.ExplicitInFragment),
            "texture2DProjLodEXT" when TextureLod => TextureCall(a, line, GlslType.Sampler2D, coordinates: ProjectiveCoordinates(a), lod: LodArgument.ExplicitInFragment),
            "textureCubeLodEXT" when TextureLod => TextureCall(a, line, GlslType.SamplerCube, coordinates: 3, lod: LodArgument.ExplicitInFragment),
            "texture2DGradEXT" when TextureLod => TextureCall(a, line, GlslType.Sampler2D, coordinates: 2, lod: LodArgument.Gradient),
            "texture2DProjGradEXT" when TextureLod => TextureCall(a, line, GlslType.Sampler2D, coordinates: ProjectiveCoordinates(a), lod: LodArgument.Gradient),
            "textureCubeGradEXT" when TextureLod => TextureCall(a, line, GlslType.SamplerCube, coordinates: 3, lod: LodArgument.Gradient),
            _ => null,
        };
    }

    // OES_standard_derivatives: the derivatives come from the 2×2 quad the
    // fragment belongs to; a fragment shaded alone gets zero.
    private Expr? Derivative(Expr[] a, string name)
    {
        if (a.Length != 1 || !IsGenFloat(a[0].Type))
        {
            return null;
        }

        _derivatives = true;
        var (code, offset) = Materialize(a[0]);
        var size = a[0].Type.Slots;
        var target = Alloc(size);
        var (useX, useY) = (name != "dFdy", name != "dFdx");
        return Result(a[0].Type, target, m =>
        {
            code?.Invoke(m);
            var M = m.M;
            var result = M.AsSpan(target, size);
            if (m.Quad is not { } quad)
            {
                result.Clear();
                return;
            }

            Span<float> dx = stackalloc float[4];
            Span<float> dy = stackalloc float[4];
            quad.Differentiate(M.AsSpan(offset, size), dx, dy);
            for (var k = 0; k < size; k++)
            {
                result[k] = useX && useY ? MathF.Abs(dx[k]) + MathF.Abs(dy[k]) : useX ? dx[k] : dy[k];
            }
        }, constant: false);
    }

    private enum LodArgument
    {
        Bias,
        Explicit,

        // EXT_shader_texture_lod: an explicit level in a fragment shader.
        ExplicitInFragment,

        // EXT_shader_texture_lod: the level comes from explicit gradients.
        Gradient,
    }

    private bool TextureLod => _fragment && _extensions.Contains("GL_EXT_shader_texture_lod");

    private static int ProjectiveCoordinates(Expr[] a) => a.Length > 1 && a[1].Type.Equals(GlslType.Vec4) ? 4 : 3;

    private delegate void Reduction(float[] memory, int[] offsets, int size, int target);

    private static bool IsGenFloat(GlslType type) => type.Kind == GlslKind.Float && (type.IsScalar || type.IsVector);

    private static bool SameGen(Expr[] a, int count) => a.Length == count && IsGenFloat(a[0].Type) && a.All(e => e.Type.Equals(a[0].Type));

    private static bool IsBoolVector(Expr[] a) => a.Length == 1 && a[0].Type.IsVector && a[0].Type.Kind == GlslKind.Bool;

    private static float Length(float[] M, int offset, int size) => MathF.Sqrt(Dot(M, offset, offset, size));

    private static float Dot(float[] M, int a, int b, int size)
    {
        var sum = 0f;
        for (var k = 0; k < size; k++)
        {
            sum += M[a + k] * M[b + k];
        }

        return sum;
    }

    private Expr? Gen1(Expr[] a, Func<float, float> f) => a.Length == 1 && IsGenFloat(a[0].Type) ? Componentwise(a[0].Type, a, f) : null;

    private Expr? Gen2(Expr[] a, Func<float, float, float> f, bool scalarSecond) =>
        a.Length == 2 && IsGenFloat(a[0].Type) && (a[1].Type.Equals(a[0].Type) || (scalarSecond && a[1].Type.Equals(GlslType.Float)))
            ? Componentwise(a[0].Type, a, f)
            : null;

    private Expr? Step(Expr[] a) =>
        a.Length == 2 && IsGenFloat(a[1].Type) && (a[0].Type.Equals(a[1].Type) || a[0].Type.Equals(GlslType.Float))
            ? Componentwise(a[1].Type, a, static (edge, x) => x < edge ? 0 : 1)
            : null;

    // The genType of a three-argument function is the type of its genType
    // arguments; the arguments the flags name may instead be a float.
    private Expr? Gen3(Expr[] a, Func<float, float, float, float> f, bool scalarFirst, bool scalarRest, bool scalarLast = false)
    {
        if (a.Length != 3)
        {
            return null;
        }

        var genType = (scalarFirst ? a[2] : a[0]).Type;
        if (!IsGenFloat(genType))
        {
            return null;
        }

        bool Fits(int index, bool scalar) => a[index].Type.Equals(genType) || (scalar && a[index].Type.Equals(GlslType.Float));

        var scalars = scalarFirst
            ? Fits(0, true) && Fits(1, true) && a[0].Type.Equals(a[1].Type)
            : scalarRest
                ? Fits(1, true) && Fits(2, true) && a[1].Type.Equals(a[2].Type)
                : Fits(1, false) && Fits(2, scalarLast);
        return scalars && Fits(scalarFirst ? 2 : 0, false) ? Componentwise(genType, a, f) : null;
    }

    private Expr? Compare(Expr[] a, Func<float, float, float> f, bool numericOnly)
    {
        if (a.Length != 2 || !a[0].Type.IsVector || !a[0].Type.Equals(a[1].Type) || (numericOnly && a[0].Type.Kind == GlslKind.Bool))
        {
            return null;
        }

        return Componentwise(GlslType.Vector(GlslKind.Bool, a[0].Type.Rows), a, f);
    }

    private Expr Reduce(Expr[] a, GlslType type, Reduction reduce)
    {
        var pieces = a.Select(Materialize).ToArray();
        var offsets = pieces.Select(static p => p.Offset).ToArray();
        GlslOp? code = null;
        foreach (var piece in pieces)
        {
            code = Seq(code, piece.Code);
        }

        var size = a[0].Type.Slots;
        var target = Alloc(type.Slots);
        return Result(type, target, m =>
        {
            code?.Invoke(m);
            reduce(m.M, offsets, size, target);
        }, a.All(static e => e.Constant));
    }

    private Expr? TextureCall(Expr[] a, int line, GlslType sampler, int coordinates, LodArgument lod)
    {
        var coordinateType = GlslType.Vector(GlslKind.Float, coordinates);
        var cube = sampler.Equals(GlslType.SamplerCube);
        var gradientType = GlslType.Vector(GlslKind.Float, cube ? 3 : 2);
        var valid = lod switch
        {
            LodArgument.Bias => a.Length is 2 or 3,
            LodArgument.Gradient => a.Length == 4 && a[2].Type.Equals(gradientType) && a[3].Type.Equals(gradientType),
            _ => a.Length == 3,
        };
        if (!valid || !a[0].Type.Equals(sampler) || !a[1].Type.Equals(coordinateType)
            || (lod != LodArgument.Gradient && a.Length == 3 && !a[2].Type.Equals(GlslType.Float)))
        {
            return null;
        }

        // GLSL ES 1.00 §8.7: the bias forms are for fragment shaders, the Lod forms for vertex shaders.
        if (lod == LodArgument.Explicit && _fragment)
        {
            throw new GlslError(line, "the Lod texture functions are only available in vertex shaders");
        }

        if (lod == LodArgument.Bias && a.Length == 3 && !_fragment)
        {
            throw new GlslError(line, "the bias argument is only available in fragment shaders");
        }

        _samples = true;
        var (samplerCode, samplerOffset) = Materialize(a[0]);
        var (coordinateCode, coordinateOffset) = Materialize(a[1]);
        var (lodCode, lodOffset) = a.Length == 3 ? Materialize(a[2]) : (null, -1);
        var code = Seq(Seq(samplerCode, coordinateCode), lodCode);
        var projective = coordinates == 4 || (coordinates == 3 && !cube);
        var divisor = coordinateOffset + coordinates - 1;
        var explicitLod = lod is LodArgument.Explicit or LodArgument.ExplicitInFragment;
        var target = Alloc(4);
        if (lod == LodArgument.Gradient)
        {
            var (dxCode, dxOffset) = Materialize(a[2]);
            var (dyCode, dyOffset) = Materialize(a[3]);
            var gradientCode = Seq(Seq(code, dxCode), dyCode);
            var size = gradientType.Slots;
            return new Expr
            {
                Type = GlslType.Vec4,
                Offset = target,
                Code = m =>
                {
                    gradientCode?.Invoke(m);
                    var M = m.M;
                    Span<float> coordinate = stackalloc float[3];
                    M.AsSpan(coordinateOffset, cube ? 3 : 2).CopyTo(coordinate);
                    if (projective)
                    {
                        coordinate[0] /= M[divisor];
                        coordinate[1] /= M[divisor];
                    }

                    m.Textures!.SampleGrad((int)M[samplerOffset], cube, coordinate, M.AsSpan(dxOffset, size), M.AsSpan(dyOffset, size), M.AsSpan(target, 4));
                },
            };
        }

        return new Expr
        {
            Type = GlslType.Vec4,
            Offset = target,
            Code = m =>
            {
                code?.Invoke(m);
                var M = m.M;
                var (s, t, r) = (M[coordinateOffset], M[coordinateOffset + 1], cube ? M[coordinateOffset + 2] : 0);
                if (projective)
                {
                    s /= M[divisor];
                    t /= M[divisor];
                }

                m.Textures!.Sample(m, (int)M[samplerOffset], cube, s, t, r, lodOffset < 0 ? 0 : M[lodOffset], explicitLod, M.AsSpan(target, 4));
            },
        };
    }
}
