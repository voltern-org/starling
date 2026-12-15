// SPDX-License-Identifier: Apache-2.0
using System.Text;

namespace Starling.Html.WebGL;

/// <summary>The basic kind of a GLSL ES 1.00 type (GLSL ES 1.00 §4.1).</summary>
internal enum GlslKind
{
    Void,
    Float,
    Int,
    Bool,
    Sampler2D,
    SamplerCube,
    Struct,
}

/// <summary>A field of a GLSL structure, with its slot offset in the structure.</summary>
internal sealed record GlslField(string Name, GlslType Type, int Offset);

/// <summary>A GLSL structure type. Two structures are the same type only when
/// they are the same declaration.</summary>
internal sealed class GlslStruct(string name, IReadOnlyList<GlslField> fields)
{
    public string Name { get; } = name;

    public IReadOnlyList<GlslField> Fields { get; } = fields;

    public int Slots { get; } = fields.Sum(static field => field.Type.Slots);

    public GlslField? Field(string name)
    {
        foreach (var field in Fields)
        {
            if (field.Name == name)
            {
                return field;
            }
        }

        return null;
    }
}

/// <summary>
/// A GLSL ES 1.00 type. Every value is stored as 32-bit float slots: an int
/// or bool takes one slot, a vector one slot per component, and a matrix one
/// slot per element in column-major order.
/// </summary>
internal sealed class GlslType : IEquatable<GlslType>
{
    public static readonly GlslType Void = new(GlslKind.Void, 0, 0);
    public static readonly GlslType Float = new(GlslKind.Float, 1, 1);
    public static readonly GlslType Int = new(GlslKind.Int, 1, 1);
    public static readonly GlslType Bool = new(GlslKind.Bool, 1, 1);
    public static readonly GlslType Sampler2D = new(GlslKind.Sampler2D, 1, 1);
    public static readonly GlslType SamplerCube = new(GlslKind.SamplerCube, 1, 1);
    public static readonly GlslType Vec2 = new(GlslKind.Float, 2, 1);
    public static readonly GlslType Vec3 = new(GlslKind.Float, 3, 1);
    public static readonly GlslType Vec4 = new(GlslKind.Float, 4, 1);
    public static readonly GlslType Mat2 = new(GlslKind.Float, 2, 2);
    public static readonly GlslType Mat3 = new(GlslKind.Float, 3, 3);
    public static readonly GlslType Mat4 = new(GlslKind.Float, 4, 4);

    private GlslType(GlslKind kind, int rows, int columns, GlslStruct? structure = null, GlslType? element = null, int arrayLength = 0)
    {
        Kind = kind;
        Rows = rows;
        Columns = columns;
        Struct = structure;
        Element = element;
        ArrayLength = arrayLength;
    }

    public GlslKind Kind { get; }

    /// <summary>Components of a vector, or rows of a matrix. One for a scalar.</summary>
    public int Rows { get; }

    /// <summary>Columns of a matrix. One for a scalar or a vector.</summary>
    public int Columns { get; }

    public GlslStruct? Struct { get; }

    /// <summary>The element type of an array, or null for a type that is not one.</summary>
    public GlslType? Element { get; }

    public int ArrayLength { get; }

    public bool IsArray => Element is not null;

    public bool IsScalar => !IsArray && Kind is GlslKind.Float or GlslKind.Int or GlslKind.Bool && Rows == 1 && Columns == 1;

    public bool IsVector => !IsArray && Kind is GlslKind.Float or GlslKind.Int or GlslKind.Bool && Rows > 1 && Columns == 1;

    public bool IsMatrix => !IsArray && Kind == GlslKind.Float && Columns > 1;

    public bool IsNumeric => !IsArray && Kind is GlslKind.Float or GlslKind.Int;

    public bool IsSampler => Kind is GlslKind.Sampler2D or GlslKind.SamplerCube;

    /// <summary>True for a type that holds a sampler anywhere inside it.</summary>
    public bool ContainsSampler => IsArray ? Element!.ContainsSampler : Kind == GlslKind.Struct ? Struct!.Fields.Any(static f => f.Type.ContainsSampler) : IsSampler;

    /// <summary>Float slots a value of this type takes.</summary>
    public int Slots => IsArray ? Element!.Slots * ArrayLength : Kind == GlslKind.Struct ? Struct!.Slots : Rows * Columns;

    /// <summary>The scalar type of a vector or matrix component.</summary>
    public GlslType ComponentType => Kind switch
    {
        GlslKind.Int => Int,
        GlslKind.Bool => Bool,
        _ => Float,
    };

    public static GlslType Vector(GlslKind kind, int size) => (kind, size) switch
    {
        (GlslKind.Float, 1) => Float,
        (GlslKind.Int, 1) => Int,
        (GlslKind.Bool, 1) => Bool,
        (GlslKind.Float, 2) => Vec2,
        (GlslKind.Float, 3) => Vec3,
        (GlslKind.Float, 4) => Vec4,
        _ => new GlslType(kind, size, 1),
    };

    public static GlslType Matrix(int size) => size switch
    {
        2 => Mat2,
        3 => Mat3,
        _ => Mat4,
    };

    public static GlslType OfStruct(GlslStruct structure) => new(GlslKind.Struct, 1, 1, structure);

    public static GlslType ArrayOf(GlslType element, int length) => new(element.Kind, element.Rows, element.Columns, element.Struct, element, length);

    /// <summary>The type a vector or matrix index gives: a component or a column.</summary>
    public GlslType IndexedType => IsArray ? Element! : IsMatrix ? Vector(GlslKind.Float, Rows) : ComponentType;

    /// <summary>The type name that GLSL source and <c>getActiveUniform</c> use.</summary>
    public string Name => IsArray ? $"{Element!.Name}[{ArrayLength}]" : NameOfElement();

    public bool Equals(GlslType? other)
    {
        if (other is null)
        {
            return false;
        }

        if (ReferenceEquals(this, other))
        {
            return true;
        }

        return Kind == other.Kind && Rows == other.Rows && Columns == other.Columns && ReferenceEquals(Struct, other.Struct)
            && ArrayLength == other.ArrayLength && Equals(Element, other.Element);
    }

    public override bool Equals(object? obj) => obj is GlslType type && Equals(type);

    public override int GetHashCode() => HashCode.Combine(Kind, Rows, Columns, ArrayLength, Struct);

    public override string ToString() => Name;

    private string NameOfElement()
    {
        if (Kind == GlslKind.Struct)
        {
            return Struct!.Name;
        }

        if (IsMatrix)
        {
            return $"mat{Rows}";
        }

        var builder = new StringBuilder();
        if (Rows > 1)
        {
            builder.Append(Kind switch { GlslKind.Int => "ivec", GlslKind.Bool => "bvec", _ => "vec" }).Append(Rows);
            return builder.ToString();
        }

        return Kind switch
        {
            GlslKind.Void => "void",
            GlslKind.Int => "int",
            GlslKind.Bool => "bool",
            GlslKind.Sampler2D => "sampler2D",
            GlslKind.SamplerCube => "samplerCube",
            _ => "float",
        };
    }
}
