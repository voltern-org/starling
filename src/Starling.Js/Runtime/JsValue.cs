using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace Starling.Js.Runtime;

/// <summary>
/// The seven JS primitive value types plus Object. Backing for
/// <see cref="JsValue"/>.
/// </summary>
public enum JsValueKind : byte
{
    Undefined = 0,
    Null,
    Boolean,
    Number,
    String,
    Object,
    BigInt,
    Symbol,
}

/// <summary>
/// Tagged JS value. Struct-backed to avoid boxing for primitives. NaN-boxing
/// is a v2 optimization (wp:M7-01); for v1 the simple struct layout is fine.
/// </summary>
/// <remarks>
/// Spec abstract operations (ToNumber, ToString, ToBoolean, abstract+strict
/// equality) live on this type as static methods so the VM dispatch loop can
/// inline them. BigInt values box a <see cref="BigInteger"/> into the
/// <c>_ref</c> slot; BigIntegers are immutable so reference sharing across
/// struct copies is safe.
/// </remarks>
public readonly struct JsValue : IEquatable<JsValue>
{
    public readonly JsValueKind Kind;
    private readonly double _num;
    private readonly object? _ref;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private JsValue(JsValueKind kind, double num = 0, object? @ref = null)
    {
        Kind = kind;
        _num = num;
        _ref = @ref;
    }

    public static readonly JsValue Undefined = default;
    public static readonly JsValue Null = new(JsValueKind.Null);
    public static readonly JsValue True = new(JsValueKind.Boolean, 1);
    public static readonly JsValue False = new(JsValueKind.Boolean, 0);
    public static readonly JsValue NaN = new(JsValueKind.Number, double.NaN);
    public static readonly JsValue Zero = new(JsValueKind.Number, 0);

    private static readonly object s_noElement = new();

    /// <summary>Marks a dense array slot without an own plain element. Only
    /// <see cref="JsArray"/> stores it; it reads as undefined if it escapes.</summary>
    internal static readonly JsValue NoElement = new(JsValueKind.Undefined, 0, s_noElement);

    internal bool IsNoElement => ReferenceEquals(_ref, s_noElement);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static JsValue Number(double d) => new(JsValueKind.Number, d);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static JsValue Boolean(bool b) => new(JsValueKind.Boolean, b ? 1 : 0);

    public static JsValue String(string s) => new(JsValueKind.String, 0, s);

    /// <summary>One-code-unit strings for U+0000 to U+00FF, shared so that
    /// <c>s[i]</c>, <c>charAt</c> and <c>fromCharCode</c> do not allocate.</summary>
    private static readonly string[] Latin1Chars = CreateLatin1Chars();

    private static string[] CreateLatin1Chars()
    {
        var chars = new string[256];
        for (var i = 0; i < chars.Length; i++)
        {
            chars[i] = ((char)i).ToString();
        }

        return chars;
    }

    /// <summary>The one-code-unit String value <paramref name="c"/>.</summary>
    internal static JsValue Char(char c)
        => new(JsValueKind.String, 0, c < (char)Latin1Chars.Length ? Latin1Chars[c] : c.ToString());
    public static JsValue Object(JsObject o) => new(JsValueKind.Object, 0, o);
    /// <summary>Build a BigInt from a <see cref="BigInteger"/>. The integer
    /// is boxed once into the <c>_ref</c> slot; struct copies share it
    /// (BigInteger is immutable).</summary>
    public static JsValue BigInt(BigInteger v) => new(JsValueKind.BigInt, 0, (object)v);
    /// <summary>Legacy overload — parse decimal digits into a BigInteger.</summary>
    public static JsValue BigInt(string digits) => new(JsValueKind.BigInt, 0,
        (object)BigInteger.Parse(digits, NumberStyles.Integer, CultureInfo.InvariantCulture));
    public static JsValue Symbol(JsSymbol symbol) => new(JsValueKind.Symbol, 0, symbol);

    /// <summary>Concatenations shorter than this are copied at once; longer
    /// ones become a <see cref="JsConcatString"/> that is flattened on first
    /// read, so a loop of <c>s += x</c> stays linear.</summary>
    private const int MinConcatNodeLength = 256;

    /// <summary>The largest .NET string; above it <see cref="string.Concat(string, string)"/>
    /// throws, as before concatenation nodes existed.</summary>
    internal const int MaxStringLength = 0x3FFFFFDF;

    /// <summary>ToString(a) + ToString(b) for primitives (§13.15.3 step for
    /// string concatenation). String operands are linked without copying.</summary>
    internal static JsValue Concat(JsValue a, JsValue b)
    {
        var left = a.Kind == JsValueKind.String ? a._ref! : ToStringValue(a);
        var right = b.Kind == JsValueKind.String ? b._ref! : ToStringValue(b);
        if (LengthOf(left) == 0)
        {
            return new JsValue(JsValueKind.String, 0, right);
        }

        if (LengthOf(right) == 0)
        {
            return new JsValue(JsValueKind.String, 0, left);
        }

        var length = (long)LengthOf(left) + LengthOf(right);
        if (length < MinConcatNodeLength || length > MaxStringLength)
        {
            return String(string.Concat(StringOf(left), StringOf(right)));
        }

        return new JsValue(JsValueKind.String, 0, new JsConcatString(left, right, (int)length));
    }

    /// <summary>Substrings shorter than this are copied at once; longer ones
    /// become a <see cref="JsSliceString"/> that copies on first read.</summary>
    private const int MinSliceNodeLength = 256;

    /// <summary>The String value of <paramref name="length"/> code units of
    /// <paramref name="s"/> from <paramref name="start"/>. The range must lie
    /// within <paramref name="s"/>.</summary>
    internal static JsValue Substring(string s, int start, int length)
    {
        if (length == s.Length)
        {
            return String(s);
        }

        return length < MinSliceNodeLength
            ? String(s.Substring(start, length))
            : new JsValue(JsValueKind.String, 0, new JsSliceString(s, start, length));
    }

    private static int LengthOf(object s) => s switch
    {
        string str => str.Length,
        JsConcatString rope => rope.Length,
        _ => ((JsSliceString)s).Length,
    };

    private static string StringOf(object s) => s as string ?? FlattenNode(s);

    private static string FlattenNode(object s)
        => s is JsConcatString rope ? rope.Flatten() : ((JsSliceString)s).Flatten();

    /// <summary>The string payload of a String value, flattening a lazy
    /// node on first use.</summary>
    private string Str => _ref as string ?? FlattenNode(_ref!);

    /// <summary>Length in UTF-16 code units of a String value, without
    /// flattening a lazy node.</summary>
    internal int StringLength => Kind == JsValueKind.String
        ? LengthOf(_ref!)
        : throw new InvalidOperationException($"value is {Kind}, not String");

    public bool IsUndefined => Kind == JsValueKind.Undefined;
    public bool IsNull => Kind == JsValueKind.Null;
    public bool IsNullish => Kind is JsValueKind.Undefined or JsValueKind.Null;
    public bool IsBoolean => Kind == JsValueKind.Boolean;
    public bool IsNumber => Kind == JsValueKind.Number;
    public bool IsString => Kind == JsValueKind.String;
    public bool IsObject => Kind == JsValueKind.Object;
    public bool IsSymbol => Kind == JsValueKind.Symbol;
    public bool IsBigInt => Kind == JsValueKind.BigInt;

    public double AsNumber => Kind == JsValueKind.Number
        ? _num
        : throw new InvalidOperationException($"value is {Kind}, not Number");

    /// <summary>The Number value, or 1/0 for a Boolean, without a kind check.
    /// Meaningless for other kinds.</summary>
    internal double NumericPayload => _num;

    /// <summary>The Object value, or null for any other kind.</summary>
    internal JsObject? AsObjectOrNull => Kind == JsValueKind.Object ? (JsObject)_ref! : null;

    /// <summary>Writes <paramref name="source"/> to <paramref name="slot"/>.
    /// Undefined, Null, Boolean and Number hold no reference, so their copy
    /// skips the GC write barrier.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void Copy(in JsValue source, ref JsValue slot)
    {
        if (source.Kind <= JsValueKind.Number)
        {
            slot = new JsValue(source.Kind, source._num);
        }
        else
        {
            slot = source;
        }
    }

    public bool AsBool => Kind == JsValueKind.Boolean
        ? _num != 0
        : throw new InvalidOperationException($"value is {Kind}, not Boolean");
    public string AsString => Kind == JsValueKind.String
        ? Str
        : throw new InvalidOperationException($"value is {Kind}, not String");
    // Only Object(JsObject) makes an Object value, so the cast cannot fail.
    // The throw sits in a helper so that property reads inline this getter.
    public JsObject AsObject => Kind == JsValueKind.Object
        ? Unsafe.As<JsObject>(_ref!)
        : ThrowNotKind<JsObject>(Kind, "Object");

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static T ThrowNotKind<T>(JsValueKind kind, string expected)
        => throw new InvalidOperationException($"value is {kind}, not {expected}");
    public JsSymbol AsSymbol => Kind == JsValueKind.Symbol
        ? (JsSymbol)_ref!
        : throw new InvalidOperationException($"value is {Kind}, not Symbol");
    public BigInteger AsBigInt => Kind == JsValueKind.BigInt
        ? (BigInteger)_ref!
        : throw new InvalidOperationException($"value is {Kind}, not BigInt");

    // -----------------------------------------------------------------------
    // ES2024 abstract operations
    // -----------------------------------------------------------------------

    /// <summary>ToBoolean per §7.1.2.</summary>
    public static bool ToBoolean(JsValue v) => v.Kind switch
    {
        JsValueKind.Undefined => false,
        JsValueKind.Null => false,
        JsValueKind.Boolean => v._num != 0,
        JsValueKind.Number => v._num != 0 && !double.IsNaN(v._num),
        JsValueKind.String => v.StringLength > 0,
        JsValueKind.Object => !((JsObject)v._ref!).IsHTMLDDA,
        JsValueKind.BigInt => !((BigInteger)v._ref!).IsZero,
        JsValueKind.Symbol => true,
        _ => false,
    };

    /// <summary>ToNumber per §7.1.4. BigInt → Number throws TypeError per
    /// spec; surfaced here as InvalidOperationException for host callers,
    /// lifted to a JS TypeError by the VM at the operator boundary.</summary>
    public static double ToNumber(JsValue v) => v.Kind switch
    {
        JsValueKind.Undefined => double.NaN,
        JsValueKind.Null => 0,
        JsValueKind.Boolean => v._num,
        JsValueKind.Number => v._num,
        JsValueKind.String => ParseNumber(v.Str),
        JsValueKind.Object => double.NaN, // simplified: real spec calls ToPrimitive then ToNumber
        JsValueKind.BigInt => throw new InvalidOperationException("can't convert BigInt to Number"),
        JsValueKind.Symbol => throw new InvalidOperationException("can't convert Symbol to Number"),
        _ => double.NaN,
    };

    private static double ParseNumber(string s)
    {
        s = s.Trim();
        if (s.Length == 0)
        {
            return 0;
        }

        if (TryParsePrefixedInteger(s, out var integer))
        {
            return (double)integer;
        }

        if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d))
        {
            return d;
        }

        return double.NaN;
    }

    private static bool TryParsePrefixedInteger(string s, out BigInteger value)
    {
        value = default;
        if (s.Length < 3 || s[0] != '0')
        {
            return false;
        }

        var radix = s[1] switch
        {
            'x' or 'X' => 16,
            'o' or 'O' => 8,
            'b' or 'B' => 2,
            _ => 0,
        };
        if (radix == 0)
        {
            return false;
        }

        return TryParseIntegerDigits(s.AsSpan(2), radix, out value);
    }

    internal static bool TryStringToBigInt(string s, out BigInteger value)
    {
        s = s.Trim();
        if (s.Length == 0)
        {
            value = BigInteger.Zero;
            return true;
        }

        if (TryParsePrefixedInteger(s, out value))
        {
            return true;
        }

        return BigInteger.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }

    private static bool TryParseIntegerDigits(ReadOnlySpan<char> digits, int radix, out BigInteger value)
    {
        value = BigInteger.Zero;
        if (digits.Length == 0)
        {
            return false;
        }

        foreach (var ch in digits)
        {
            int digit;
            if (ch is >= '0' and <= '9')
            {
                digit = ch - '0';
            }
            else if (ch is >= 'a' and <= 'f')
            {
                digit = ch - 'a' + 10;
            }
            else if (ch is >= 'A' and <= 'F')
            {
                digit = ch - 'A' + 10;
            }
            else
            {
                return false;
            }

            if (digit >= radix)
            {
                return false;
            }

            value = value * radix + digit;
        }

        return true;
    }

    /// <summary>ToString per §7.1.17.</summary>
    public static string ToStringValue(JsValue v) => v.Kind switch
    {
        JsValueKind.Undefined => "undefined",
        JsValueKind.Null => "null",
        JsValueKind.Boolean => v._num != 0 ? "true" : "false",
        JsValueKind.Number => NumberToString(v._num),
        JsValueKind.String => v.Str,
        JsValueKind.Object => "[object Object]", // simplified
        JsValueKind.BigInt => ((BigInteger)v._ref!).ToString(CultureInfo.InvariantCulture),
        JsValueKind.Symbol => ((JsSymbol)v._ref!).DescriptiveString,
        _ => "",
    };

    private static string NumberToString(double d)
    {
        // Integers up to 2^53 print all their digits; -0 prints as "0".
        if (d == Math.Truncate(d) && Math.Abs(d) <= 9007199254740992d)
        {
            return ((long)d).ToString(CultureInfo.InvariantCulture);
        }

        Span<char> buffer = stackalloc char[NumberConversion.MaxFormattedLength];
        return new string(buffer[..NumberConversion.FormatNumber(d, buffer)]);
    }

    /// <summary>Strict equality per §7.2.16 (no coercion).</summary>
    public static bool StrictEquals(JsValue a, JsValue b)
    {
        if (a.Kind != b.Kind)
        {
            return false;
        }

        return a.Kind switch
        {
            JsValueKind.Undefined => true,
            JsValueKind.Null => true,
            JsValueKind.Boolean => a._num == b._num,
            JsValueKind.Number =>
                double.IsNaN(a._num) || double.IsNaN(b._num)
                    ? false
                    : a._num == b._num,
            JsValueKind.String => string.Equals(a.Str, b.Str, StringComparison.Ordinal),
            JsValueKind.Object => ReferenceEquals(a._ref, b._ref),
            JsValueKind.BigInt => ((BigInteger)a._ref!).Equals((BigInteger)b._ref!),
            JsValueKind.Symbol => ReferenceEquals(a._ref, b._ref),
            _ => false,
        };
    }

    /// <summary>Abstract (loose) equality per §7.2.15. Performs type coercion.</summary>
    public static bool AbstractEquals(JsValue a, JsValue b)
    {
        if (a.Kind == b.Kind)
        {
            return StrictEquals(a, b);
        }
        // null == undefined.
        if (a.IsNullish && b.IsNullish)
        {
            return true;
        }

        // §B.3.6.2 — an [[IsHTMLDDA]] object equals null and undefined.
        if ((a.IsNullish && b.IsObject && b.AsObject.IsHTMLDDA) || (b.IsNullish && a.IsObject && a.AsObject.IsHTMLDDA))
        {
            return true;
        }
        // Number == String → coerce string to number.
        if (a.IsNumber && b.IsString)
        {
            return !double.IsNaN(b._num /* unused */) && a._num == ParseNumber(b.Str);
        }

        if (a.IsString && b.IsNumber)
        {
            return ParseNumber(a.Str) == b._num;
        }
        // §7.2.15 — BigInt cross-type loose equality (Number / String).
        if (a.IsBigInt && b.IsNumber)
        {
            return BigIntEqualsNumber((BigInteger)a._ref!, b._num);
        }

        if (a.IsNumber && b.IsBigInt)
        {
            return BigIntEqualsNumber((BigInteger)b._ref!, a._num);
        }

        if (a.IsBigInt && b.IsString)
        {
            return BigIntEqualsString((BigInteger)a._ref!, b.Str);
        }

        if (a.IsString && b.IsBigInt)
        {
            return BigIntEqualsString((BigInteger)b._ref!, a.Str);
        }
        // Boolean → Number (either side).
        if (a.IsBoolean)
        {
            return AbstractEquals(Number(a._num), b);
        }

        if (b.IsBoolean)
        {
            return AbstractEquals(a, Number(b._num));
        }
        // Number-or-String == Object → coerce object to primitive (simplified: false).
        return false;
    }

    /// <summary>§7.2.15 BigInt == Number step: equal only for a finite,
    /// integer-valued Number with the same value.</summary>
    private static bool BigIntEqualsNumber(BigInteger b, double n)
    {
        if (double.IsNaN(n) || double.IsInfinity(n))
        {
            return false;
        }

        if (n != Math.Truncate(n))
        {
            return false;
        }

        return b == new BigInteger(n);
    }

    /// <summary>§7.2.15 BigInt == String step: equal when StringToBigInt
    /// successfully parses the string to the same value.</summary>
    private static bool BigIntEqualsString(BigInteger b, string s)
    {
        if (!TryStringToBigInt(s, out var parsed))
        {
            return false;
        }

        return b == parsed;
    }

    public bool Equals(JsValue other) => StrictEquals(this, other);
    public override bool Equals(object? obj) => obj is JsValue v && Equals(v);
    public override int GetHashCode() => HashCode.Combine(Kind, _num, Kind == JsValueKind.String ? Str : _ref);

    public override string ToString() => ToStringValue(this);
}
