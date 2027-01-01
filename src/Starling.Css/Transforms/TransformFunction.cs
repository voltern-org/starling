// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Values;

namespace Starling.Css.Transforms;

/// <summary>
/// One <c>&lt;transform-function&gt;</c> of CSS Transforms 1 and 2. Lengths
/// and percentages stay unresolved until <see cref="ToMatrix"/>.
/// </summary>
public abstract record TransformFunction
{
    private protected TransformFunction()
    {
    }

    /// <summary>The function name that the value serializes as, when one is known.</summary>
    internal TransformFunctionSyntax Syntax { get; init; }

    /// <summary>The function's matrix, with percentages resolved against the context's reference box.</summary>
    public abstract TransformMatrix ToMatrix(in TransformContext context);

    /// <summary>True for a function of CSS Transforms 1; false for a 3D function.</summary>
    public abstract bool Is2D { get; }

    /// <summary>True when <see cref="ToMatrix"/> reads the reference box or a font size.</summary>
    public virtual bool NeedsContext => false;

    private static string Number(double value) => TransformMatrix.FormatNumber(value);

    private static string FormatAngle(CssAngle angle) => angle.Unit == CssAngleUnit.Degrees
        ? Number(angle.Value) + "deg"
        : angle.ToString();

    /// <summary><c>translate()</c>, <c>translateX()</c> and <c>translateY()</c>.</summary>
    public sealed record Translate(LengthPercentage X, LengthPercentage Y) : TransformFunction
    {
        public override TransformMatrix ToMatrix(in TransformContext context)
            => TransformMatrix.Translate(X.Resolve(context.Width, context), Y.Resolve(context.Height, context), 0);

        public override bool Is2D => true;

        public override bool NeedsContext => X.NeedsContext || Y.NeedsContext;

        public override string ToString()
        {
            if (Syntax == TransformFunctionSyntax.TranslateX)
            {
                return $"translateX({X})";
            }

            if (Syntax == TransformFunctionSyntax.TranslateY)
            {
                return $"translateY({Y})";
            }

            return Syntax == TransformFunctionSyntax.Translate && Y is LengthPercentage.Fixed { Length.Value: 0 }
                ? $"translate({X})"
                : $"translate({X}, {Y})";
        }
    }

    /// <summary><c>translate3d()</c> and <c>translateZ()</c>.</summary>
    public sealed record Translate3D(LengthPercentage X, LengthPercentage Y, CssLength Z) : TransformFunction
    {
        public override TransformMatrix ToMatrix(in TransformContext context)
            => TransformMatrix.Translate(X.Resolve(context.Width, context), Y.Resolve(context.Height, context), TransformContext.ToPx(Z));

        public override bool Is2D => false;

        public override bool NeedsContext => X.NeedsContext || Y.NeedsContext || !Z.Unit.IsAbsolute();

        public override string ToString()
            => Syntax == TransformFunctionSyntax.TranslateZ
                ? $"translateZ({new LengthPercentage.Fixed(Z)})"
                : $"translate3d({X}, {Y}, {new LengthPercentage.Fixed(Z)})";
    }

    /// <summary><c>scale()</c>, <c>scaleX()</c> and <c>scaleY()</c>.</summary>
    public sealed record Scale(double X, double Y) : TransformFunction
    {
        public override TransformMatrix ToMatrix(in TransformContext context) => TransformMatrix.Scale(X, Y, 1);

        public override bool Is2D => true;

        public override string ToString() => Syntax switch
        {
            TransformFunctionSyntax.ScaleX => $"scaleX({Number(X)})",
            TransformFunctionSyntax.ScaleY => $"scaleY({Number(Y)})",
            TransformFunctionSyntax.Scale when X == Y => $"scale({Number(X)})",
            _ => $"scale({Number(X)}, {Number(Y)})",
        };
    }

    /// <summary><c>scale3d()</c> and <c>scaleZ()</c>.</summary>
    public sealed record Scale3D(double X, double Y, double Z) : TransformFunction
    {
        public override TransformMatrix ToMatrix(in TransformContext context) => TransformMatrix.Scale(X, Y, Z);

        public override bool Is2D => false;

        public override string ToString()
            => Syntax == TransformFunctionSyntax.ScaleZ
                ? $"scaleZ({Number(Z)})"
                : $"scale3d({Number(X)}, {Number(Y)}, {Number(Z)})";
    }

    /// <summary>The 2D <c>rotate()</c>.</summary>
    public sealed record Rotate(CssAngle Angle) : TransformFunction
    {
        public override TransformMatrix ToMatrix(in TransformContext context) => TransformMatrix.Rotate(Angle.InRadians);

        public override bool Is2D => true;

        public override string ToString() => $"rotate({FormatAngle(Angle)})";
    }

    /// <summary><c>rotate3d()</c>, <c>rotateX()</c>, <c>rotateY()</c> and <c>rotateZ()</c>.</summary>
    public sealed record Rotate3D(double X, double Y, double Z, CssAngle Angle) : TransformFunction
    {
        public override TransformMatrix ToMatrix(in TransformContext context)
            => TransformMatrix.Rotate(X, Y, Z, Angle.InRadians);

        public override bool Is2D => false;

        public override string ToString()
        {
            var angle = FormatAngle(Angle);
            return Syntax switch
            {
                TransformFunctionSyntax.RotateX => $"rotateX({angle})",
                TransformFunctionSyntax.RotateY => $"rotateY({angle})",
                TransformFunctionSyntax.RotateZ => $"rotateZ({angle})",
                _ => $"rotate3d({Number(X)}, {Number(Y)}, {Number(Z)}, {angle})",
            };
        }
    }

    /// <summary><c>skew()</c>.</summary>
    public sealed record Skew(CssAngle X, CssAngle Y) : TransformFunction
    {
        public override TransformMatrix ToMatrix(in TransformContext context)
            => TransformMatrix.Skew(X.InRadians, Y.InRadians);

        public override bool Is2D => true;

        public override string ToString() => $"skew({FormatAngle(X)}, {FormatAngle(Y)})";
    }

    /// <summary><c>skewX()</c>.</summary>
    public sealed record SkewX(CssAngle Angle) : TransformFunction
    {
        public override TransformMatrix ToMatrix(in TransformContext context) => TransformMatrix.Skew(Angle.InRadians, 0);

        public override bool Is2D => true;

        public override string ToString() => $"skewX({FormatAngle(Angle)})";
    }

    /// <summary><c>skewY()</c>.</summary>
    public sealed record SkewY(CssAngle Angle) : TransformFunction
    {
        public override TransformMatrix ToMatrix(in TransformContext context) => TransformMatrix.Skew(0, Angle.InRadians);

        public override bool Is2D => true;

        public override string ToString() => $"skewY({FormatAngle(Angle)})";
    }

    /// <summary><c>perspective()</c>. A null depth is <c>perspective(none)</c>, the identity.</summary>
    public sealed record Perspective(CssLength? Depth) : TransformFunction
    {
        public override TransformMatrix ToMatrix(in TransformContext context)
            => Depth is { } depth ? TransformMatrix.Perspective(TransformContext.ToPx(depth)) : TransformMatrix.Identity;

        public override bool Is2D => false;

        public override bool NeedsContext => Depth is { } depth && !depth.Unit.IsAbsolute();

        public override string ToString()
            => Depth is { } depth ? $"perspective({new LengthPercentage.Fixed(depth)})" : "perspective(none)";
    }

    /// <summary><c>matrix()</c>.</summary>
    public sealed record Matrix(Matrix2D Value) : TransformFunction
    {
        public override TransformMatrix ToMatrix(in TransformContext context) => TransformMatrix.FromAffine(Value);

        public override bool Is2D => true;

        public override string ToString() => TransformMatrix.FromAffine(Value).ToCssString();
    }

    /// <summary><c>matrix3d()</c>.</summary>
    public sealed record Matrix3D(TransformMatrix Value) : TransformFunction
    {
        public override TransformMatrix ToMatrix(in TransformContext context) => Value;

        public override bool Is2D => false;

        public override string ToString()
        {
            Span<double> m = stackalloc double[16];
            Value.CopyTo(m);
            return "matrix3d(" + string.Join(", ", m.ToArray().Select(Number)) + ")";
        }
    }

    /// <summary>
    /// An interpolation between two lists that needs the reference box:
    /// matrix interpolation where a list holds a percentage. The matrices are
    /// decomposed and blended at used-value time.
    /// </summary>
    public sealed record Interpolated(TransformList From, TransformList To, double Progress) : TransformFunction
    {
        public override TransformMatrix ToMatrix(in TransformContext context)
        {
            var from = From.ToMatrix(context);
            var to = To.ToMatrix(context);
            if (MatrixDecomposition.TryInterpolate(from, to, Progress, out var blended))
            {
                return blended;
            }

            return Progress < 0.5 ? from : to;
        }

        public override bool Is2D => From.Is2D && To.Is2D;

        public override bool NeedsContext => true;

        public override string ToString() => ToMatrix(TransformContext.Empty).ToCssString();
    }
}
