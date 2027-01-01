// SPDX-License-Identifier: Apache-2.0
using System.Globalization;
using System.Text;
using Starling.Css.Values;

namespace Starling.Css.Transforms;

/// <summary>
/// The computed value of <c>transform</c> other than <c>none</c>: a non-empty
/// list of transform functions applied left to right, so the leftmost function
/// is outermost.
/// </summary>
public sealed record TransformList : CssValue
{
    /// <summary>A list of <paramref name="functions"/>.</summary>
    /// <exception cref="ArgumentException"><paramref name="functions"/> is empty; <c>none</c> is a keyword.</exception>
    public TransformList(IReadOnlyList<TransformFunction> functions)
    {
        ArgumentNullException.ThrowIfNull(functions);
        if (functions.Count == 0)
        {
            throw new ArgumentException("A transform list holds at least one function.", nameof(functions));
        }

        Functions = functions;
    }

    public IReadOnlyList<TransformFunction> Functions { get; }

    /// <summary>True when every function is a CSS Transforms 1 function.</summary>
    public bool Is2D
    {
        get
        {
            for (var i = 0; i < Functions.Count; i++)
            {
                if (!Functions[i].Is2D)
                {
                    return false;
                }
            }

            return true;
        }
    }

    /// <summary>True when the matrix depends on the reference box or a font size.</summary>
    public bool NeedsContext
    {
        get
        {
            for (var i = 0; i < Functions.Count; i++)
            {
                if (Functions[i].NeedsContext)
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>The product of the function matrices, left to right.</summary>
    public TransformMatrix ToMatrix(in TransformContext context)
    {
        var result = Functions[0].ToMatrix(context);
        for (var i = 1; i < Functions.Count; i++)
        {
            result = result.Multiply(Functions[i].ToMatrix(context));
        }

        return result;
    }

    public bool Equals(TransformList? other)
        => other is not null && Functions.SequenceEqual(other.Functions);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        foreach (var function in Functions)
        {
            hash.Add(function);
        }

        return hash.ToHashCode();
    }

    /// <summary>The functions, space separated, with lengths in computed form.</summary>
    public override string ToString() => string.Join(" ", Functions);
}

/// <summary>The computed value of <c>translate</c> other than <c>none</c>.</summary>
public sealed record TranslateValue(LengthPercentage X, LengthPercentage Y, CssLength Z) : CssValue
{
    public TransformMatrix ToMatrix(in TransformContext context)
        => TransformMatrix.Translate(X.Resolve(context.Width, context), Y.Resolve(context.Height, context), TransformContext.ToPx(Z));

    public bool Is2D => Z.Value == 0;

    /// <summary>Omit a zero z and a zero y length, but retain a y percentage.</summary>
    public override string ToString()
    {
        var text = new StringBuilder(X.ToString());
        if (Z.Value != 0)
        {
            return text.Append(' ').Append(Y).Append(' ').Append(new LengthPercentage.Fixed(Z)).ToString();
        }

        if (Y is not LengthPercentage.Fixed { IsZero: true })
        {
            text.Append(' ').Append(Y);
        }

        return text.ToString();
    }
}

/// <summary>The computed value of <c>scale</c> other than <c>none</c>.</summary>
public sealed record ScaleValue(double X, double Y, double Z) : CssValue
{
    public TransformMatrix ToMatrix() => TransformMatrix.Scale(X, Y, Z);

    public bool Is2D => Z == 1;

    /// <summary>CSS Transforms 2: a z of 1 is omitted, then a y equal to x.</summary>
    public override string ToString()
    {
        var x = TransformMatrix.FormatNumber(X);
        if (Z != 1)
        {
            return $"{x} {TransformMatrix.FormatNumber(Y)} {TransformMatrix.FormatNumber(Z)}";
        }

        return Y == X ? x : $"{x} {TransformMatrix.FormatNumber(Y)}";
    }
}

/// <summary>
/// The computed value of <c>rotate</c> other than <c>none</c>: an angle about
/// an axis. A bare angle rotates about the z axis.
/// </summary>
public sealed record RotateValue(double AxisX, double AxisY, double AxisZ, CssAngle Angle) : CssValue
{
    public TransformMatrix ToMatrix()
        => AxisX == 0 && AxisY == 0 && AxisZ > 0
            ? TransformMatrix.Rotate(Angle.InRadians)
            : TransformMatrix.Rotate(AxisX, AxisY, AxisZ, Angle.InRadians);

    public bool Is2D => AxisX == 0 && AxisY == 0 && AxisZ > 0;

    /// <summary>
    /// An axis along positive x or y serialises as its keyword, one along
    /// positive z is omitted, and any other keeps its three numbers. The angle
    /// is in degrees.
    /// </summary>
    public override string ToString()
    {
        var degrees = Angle.InDegrees;
        if (AxisX == 0 && AxisY == 0)
        {
            if (AxisZ > 0)
            {
                return FormatDegrees(degrees);
            }

            if (AxisZ < 0)
            {
                return FormatDegrees(-degrees);
            }

            return "0 0 0 " + FormatDegrees(degrees);
        }

        if (AxisY == 0 && AxisZ == 0)
        {
            return "x " + FormatDegrees(AxisX > 0 ? degrees : -degrees);
        }

        if (AxisX == 0 && AxisZ == 0)
        {
            return "y " + FormatDegrees(AxisY > 0 ? degrees : -degrees);
        }

        return string.Create(CultureInfo.InvariantCulture,
            $"{TransformMatrix.FormatNumber(AxisX)} {TransformMatrix.FormatNumber(AxisY)} {TransformMatrix.FormatNumber(AxisZ)} {FormatDegrees(degrees)}");
    }

    private static string FormatDegrees(double degrees) => TransformMatrix.FormatNumber(degrees) + "deg";
}
