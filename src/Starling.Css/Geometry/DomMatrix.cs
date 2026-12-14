// SPDX-License-Identifier: Apache-2.0
using Starling.Common.Text;
using Starling.Dom;

namespace Starling.Css.Geometry;

/// <summary>
/// <see href="https://drafts.csswg.org/geometry/#DOMMatrix">Geometry § 6</see>
/// <c>DOMMatrixReadOnly</c>: a 4x4 matrix with an "is 2D" flag. The immutable
/// transform methods return a new <see cref="DomMatrix"/>.
/// </summary>
public class DomMatrixReadOnly
{
    // m11 through m44 in column-major order; see Matrix4.
    private protected readonly double[] m = new double[Matrix4.Size];
    private protected bool is2D;

    /// <summary>The value this object reflects, or null for a plain object.</summary>
    internal GeometryReflection? Reflection { get; set; }

    /// <summary>Makes this the 2D matrix [a b c d e f] without notifying
    /// <see cref="Reflection"/>.</summary>
    internal void Assign2D(double a, double b, double c, double d, double e, double f)
    {
        Matrix4.From2D(a, b, c, d, e, f).CopyTo(m, 0);
        is2D = true;
    }

    public DomMatrixReadOnly(AbstractMatrix matrix)
    {
        matrix.Elements.CopyTo(m);
        is2D = matrix.Is2D;
    }

    public double A => m[0];
    public double B => m[1];
    public double C => m[4];
    public double D => m[5];
    public double E => m[12];
    public double F => m[13];
    public double M11 => m[0];
    public double M12 => m[1];
    public double M13 => m[2];
    public double M14 => m[3];
    public double M21 => m[4];
    public double M22 => m[5];
    public double M23 => m[6];
    public double M24 => m[7];
    public double M31 => m[8];
    public double M32 => m[9];
    public double M33 => m[10];
    public double M34 => m[11];
    public double M41 => m[12];
    public double M42 => m[13];
    public double M43 => m[14];
    public double M44 => m[15];

    public bool Is2D => is2D;

    public bool IsIdentity =>
        m[0] == 1 && m[1] == 0 && m[2] == 0 && m[3] == 0
        && m[4] == 0 && m[5] == 1 && m[6] == 0 && m[7] == 0
        && m[8] == 0 && m[9] == 0 && m[10] == 1 && m[11] == 0
        && m[12] == 0 && m[13] == 0 && m[14] == 0 && m[15] == 1;

    public DomMatrix Translate(double tx, double ty, double tz) => Copy().TranslateSelf(tx, ty, tz);

    /// <summary>A null <paramref name="scaleY"/> was omitted and takes <paramref name="scaleX"/>.</summary>
    public DomMatrix Scale(double scaleX, double? scaleY, double scaleZ, double originX, double originY, double originZ) =>
        Copy().ScaleSelf(scaleX, scaleY ?? scaleX, scaleZ, originX, originY, originZ);

    public DomMatrix ScaleNonUniform(double scaleX, double scaleY) => Copy().ScaleSelf(scaleX, scaleY, 1, 0, 0, 0);

    public DomMatrix Scale3d(double scale, double originX, double originY, double originZ) =>
        Copy().Scale3dSelf(scale, originX, originY, originZ);

    /// <summary>A null angle was omitted; see <see cref="DomMatrix.RotateSelf"/>.</summary>
    public DomMatrix Rotate(double rotX, double? rotY, double? rotZ) => Copy().RotateSelf(rotX, rotY, rotZ);

    public DomMatrix RotateFromVector(double x, double y) => Copy().RotateFromVectorSelf(x, y);

    public DomMatrix RotateAxisAngle(double x, double y, double z, double angle) => Copy().RotateAxisAngleSelf(x, y, z, angle);

    public DomMatrix SkewX(double sx) => Copy().SkewXSelf(sx);

    public DomMatrix SkewY(double sy) => Copy().SkewYSelf(sy);

    public DomMatrix Multiply(AbstractMatrix other) => Copy().MultiplySelf(other);

    public DomMatrix FlipX()
    {
        var result = Copy();
        Matrix4.PostMultiply(result.m, Matrix4.From2D(-1, 0, 0, 1, 0, 0));
        return result;
    }

    public DomMatrix FlipY()
    {
        var result = Copy();
        Matrix4.PostMultiply(result.m, Matrix4.From2D(1, 0, 0, -1, 0, 0));
        return result;
    }

    public DomMatrix Inverse() => Copy().InvertSelf();

    public DomPoint TransformPoint(DomPointInit point) => Snapshot().Transform(DomPoint.FromPoint(point));

    /// <summary>m11 through m44 in column-major order, rounded to single precision.</summary>
    public float[] ToFloat32Array()
    {
        var result = new float[Matrix4.Size];
        for (int i = 0; i < result.Length; i++)
        {
            result[i] = (float)m[i];
        }

        return result;
    }

    /// <summary>m11 through m44 in column-major order.</summary>
    public double[] ToFloat64Array() => m.ToArray();

    /// <summary>The <c>matrix()</c> or <c>matrix3d()</c> CSS text, with each
    /// number as ECMAScript ToString prints it.</summary>
    /// <exception cref="DomException">InvalidStateError: an element is NaN or infinite.</exception>
    public string Stringify()
    {
        foreach (double element in m)
        {
            if (!double.IsFinite(element))
            {
                throw DomException.Create("InvalidStateError", "The matrix has a non-finite element, which CSS cannot represent.");
            }
        }

        ReadOnlySpan<byte> affine = [0, 1, 4, 5, 12, 13];
        var count = is2D ? affine.Length : m.Length;
        ReadOnlySpan<char> prefix = is2D ? "matrix(" : "matrix3d(";
        Span<char> text = stackalloc char[prefix.Length + (EcmaNumber.MaxFormattedLength + 2) * count];
        prefix.CopyTo(text);
        var length = prefix.Length;
        for (int i = 0; i < count; i++)
        {
            if (i > 0)
            {
                text[length++] = ',';
                text[length++] = ' ';
            }

            length += EcmaNumber.Format(m[is2D ? affine[i] : i], text[length..]);
        }

        text[length++] = ')';
        return new string(text[..length]);
    }

    private DomMatrix Copy() => new(Snapshot());

    private AbstractMatrix Snapshot() => AbstractMatrix.CreateExact(m.ToArray(), is2D);
}

/// <summary><c>DOMMatrix</c>: a <see cref="DomMatrixReadOnly"/> that script can
/// change. Each <c>*Self</c> method changes this matrix and returns it.</summary>
public sealed class DomMatrix : DomMatrixReadOnly
{
    public DomMatrix(AbstractMatrix matrix) : base(matrix)
    {
    }

    public new double A
    {
        get => m[0];
        set
        {
            Reflection?.CheckWritable();
            m[0] = value;
            Reflection?.Changed();
        }
    }

    public new double B
    {
        get => m[1];
        set
        {
            Reflection?.CheckWritable();
            m[1] = value;
            Reflection?.Changed();
        }
    }

    public new double C
    {
        get => m[4];
        set
        {
            Reflection?.CheckWritable();
            m[4] = value;
            Reflection?.Changed();
        }
    }

    public new double D
    {
        get => m[5];
        set
        {
            Reflection?.CheckWritable();
            m[5] = value;
            Reflection?.Changed();
        }
    }

    public new double E
    {
        get => m[12];
        set
        {
            Reflection?.CheckWritable();
            m[12] = value;
            Reflection?.Changed();
        }
    }

    public new double F
    {
        get => m[13];
        set
        {
            Reflection?.CheckWritable();
            m[13] = value;
            Reflection?.Changed();
        }
    }

    public new double M11
    {
        get => m[0];
        set
        {
            Reflection?.CheckWritable();
            m[0] = value;
            Reflection?.Changed();
        }
    }

    public new double M12
    {
        get => m[1];
        set
        {
            Reflection?.CheckWritable();
            m[1] = value;
            Reflection?.Changed();
        }
    }

    public new double M13
    {
        get => m[2];
        set
        {
            Reflection?.CheckWritable();
            Set3D(2, value, 0);
            Reflection?.Changed();
        }
    }

    public new double M14
    {
        get => m[3];
        set
        {
            Reflection?.CheckWritable();
            Set3D(3, value, 0);
            Reflection?.Changed();
        }
    }

    public new double M21
    {
        get => m[4];
        set
        {
            Reflection?.CheckWritable();
            m[4] = value;
            Reflection?.Changed();
        }
    }

    public new double M22
    {
        get => m[5];
        set
        {
            Reflection?.CheckWritable();
            m[5] = value;
            Reflection?.Changed();
        }
    }

    public new double M23
    {
        get => m[6];
        set
        {
            Reflection?.CheckWritable();
            Set3D(6, value, 0);
            Reflection?.Changed();
        }
    }

    public new double M24
    {
        get => m[7];
        set
        {
            Reflection?.CheckWritable();
            Set3D(7, value, 0);
            Reflection?.Changed();
        }
    }

    public new double M31
    {
        get => m[8];
        set
        {
            Reflection?.CheckWritable();
            Set3D(8, value, 0);
            Reflection?.Changed();
        }
    }

    public new double M32
    {
        get => m[9];
        set
        {
            Reflection?.CheckWritable();
            Set3D(9, value, 0);
            Reflection?.Changed();
        }
    }

    public new double M33
    {
        get => m[10];
        set
        {
            Reflection?.CheckWritable();
            Set3D(10, value, 1);
            Reflection?.Changed();
        }
    }

    public new double M34
    {
        get => m[11];
        set
        {
            Reflection?.CheckWritable();
            Set3D(11, value, 0);
            Reflection?.Changed();
        }
    }

    public new double M41
    {
        get => m[12];
        set
        {
            Reflection?.CheckWritable();
            m[12] = value;
            Reflection?.Changed();
        }
    }

    public new double M42
    {
        get => m[13];
        set
        {
            Reflection?.CheckWritable();
            m[13] = value;
            Reflection?.Changed();
        }
    }

    public new double M43
    {
        get => m[14];
        set
        {
            Reflection?.CheckWritable();
            Set3D(14, value, 0);
            Reflection?.Changed();
        }
    }

    public new double M44
    {
        get => m[15];
        set
        {
            Reflection?.CheckWritable();
            Set3D(15, value, 1);
            Reflection?.Changed();
        }
    }

    // Geometry § 6.4: a 3D element other than its identity value clears "is 2D"
    // for good. NaN compares unequal, so it clears the flag too.
    private void Set3D(int index, double value, double identity)
    {
        m[index] = value;
        if (value != identity)
        {
            is2D = false;
        }
    }

    public DomMatrix MultiplySelf(AbstractMatrix other)
    {
        Reflection?.CheckWritable();
        Matrix4.PostMultiply(m, other.Elements);
        is2D &= other.Is2D;
        Reflection?.Changed();
        return this;
    }

    public DomMatrix PreMultiplySelf(AbstractMatrix other)
    {
        Reflection?.CheckWritable();
        Matrix4.PreMultiply(m, other.Elements);
        is2D &= other.Is2D;
        Reflection?.Changed();
        return this;
    }

    public DomMatrix TranslateSelf(double tx, double ty, double tz)
    {
        Reflection?.CheckWritable();
        TranslateInPlace(tx, ty, tz);
        Reflection?.Changed();
        return this;
    }

    private void TranslateInPlace(double tx, double ty, double tz)
    {
        Matrix4.PostMultiply(m, Matrix4.Translation(tx, ty, tz));
        if (tz != 0)
        {
            is2D = false;
        }
    }

    /// <summary>A null <paramref name="scaleY"/> was omitted and takes <paramref name="scaleX"/>.</summary>
    public DomMatrix ScaleSelf(double scaleX, double? scaleY, double scaleZ, double originX, double originY, double originZ)
    {
        Reflection?.CheckWritable();
        TranslateInPlace(originX, originY, originZ);
        Matrix4.PostMultiply(m, Matrix4.Scaling(scaleX, scaleY ?? scaleX, scaleZ));
        TranslateInPlace(-originX, -originY, -originZ);
        if (scaleZ != 1)
        {
            is2D = false;
        }

        Reflection?.Changed();
        return this;
    }

    public DomMatrix Scale3dSelf(double scale, double originX, double originY, double originZ)
    {
        Reflection?.CheckWritable();
        TranslateInPlace(originX, originY, originZ);
        Matrix4.PostMultiply(m, Matrix4.Scaling(scale, scale, scale));
        TranslateInPlace(-originX, -originY, -originZ);
        if (scale != 1)
        {
            is2D = false;
        }

        Reflection?.Changed();
        return this;
    }

    /// <summary>Angles in degrees. With only <paramref name="rotX"/> given, it is the
    /// rotation about the z axis. Other omitted (null) angles are 0.</summary>
    public DomMatrix RotateSelf(double rotX, double? rotY, double? rotZ)
    {
        Reflection?.CheckWritable();
        if (rotY is null && rotZ is null)
        {
            rotZ = rotX;
            rotX = 0;
        }

        double y = rotY ?? 0;
        double z = rotZ ?? 0;
        if (rotX != 0 || y != 0)
        {
            is2D = false;
        }

        Matrix4.PostMultiply(m, Matrix4.Rotation(0, 0, 1, Matrix4.Radians(z)));
        Matrix4.PostMultiply(m, Matrix4.Rotation(0, 1, 0, Matrix4.Radians(y)));
        Matrix4.PostMultiply(m, Matrix4.Rotation(1, 0, 0, Matrix4.Radians(rotX)));
        Reflection?.Changed();
        return this;
    }

    public DomMatrix RotateFromVectorSelf(double x, double y)
    {
        Reflection?.CheckWritable();
        // Atan2 of two zeros can be ±π; the spec fixes that angle at 0.
        double radians = x == 0 && y == 0 ? 0 : Math.Atan2(y, x);
        Matrix4.PostMultiply(m, Matrix4.Rotation(0, 0, 1, radians));
        Reflection?.Changed();
        return this;
    }

    public DomMatrix RotateAxisAngleSelf(double x, double y, double z, double angle)
    {
        Reflection?.CheckWritable();
        Matrix4.PostMultiply(m, Matrix4.Rotation(x, y, z, Matrix4.Radians(angle)));
        if (x != 0 || y != 0)
        {
            is2D = false;
        }

        Reflection?.Changed();
        return this;
    }

    public DomMatrix SkewXSelf(double sx)
    {
        Reflection?.CheckWritable();
        Matrix4.PostMultiply(m, Matrix4.SkewX(Matrix4.Radians(sx)));
        Reflection?.Changed();
        return this;
    }

    public DomMatrix SkewYSelf(double sy)
    {
        Reflection?.CheckWritable();
        Matrix4.PostMultiply(m, Matrix4.SkewY(Matrix4.Radians(sy)));
        Reflection?.Changed();
        return this;
    }

    /// <summary>A matrix with no inverse becomes all NaN and 3D.</summary>
    public DomMatrix InvertSelf()
    {
        Reflection?.CheckWritable();
        if (is2D ? Matrix4.TryInvert2D(m) : Matrix4.TryInvert(m))
        {
            Reflection?.Changed();
            return this;
        }

        Array.Fill(m, double.NaN);
        is2D = false;
        Reflection?.Changed();
        return this;
    }

    /// <summary>Replaces the elements and flag with the parsed CSS transform list.</summary>
    /// <exception cref="DomException">SyntaxError: the text is not a valid transform list.</exception>
    public DomMatrix SetMatrixValue(string transformList)
    {
        Reflection?.CheckWritable();
        if (!AbstractMatrix.TryParse(transformList, out var parsed))
        {
            throw DomException.Create("SyntaxError", $"'{transformList}' is not a transform list with absolute lengths.");
        }

        parsed.Elements.CopyTo(m);
        is2D = parsed.Is2D;
        Reflection?.Changed();
        return this;
    }
}
