using System.Globalization;

namespace Starling.Css.Values;

public abstract record CssValue;

public sealed record CssKeyword(string Name) : CssValue
{
    /// <summary>
    /// The identifier as written; <see cref="Name"/> is lowercased for keyword
    /// matching. Custom identifiers, such as grid area and animation names,
    /// compare case-sensitively against this (CSS Values 4 §4.2).
    /// </summary>
    public string Ident { get; init; } = Name;

    // Keywords compare ASCII case-insensitively, so equality ignores Ident.
    public bool Equals(CssKeyword? other) => other is not null && Name == other.Name;

    public override int GetHashCode() => Name.GetHashCode(StringComparison.Ordinal);

    public override string ToString() => Name;
}

public sealed record CssNumber(double Value) : CssValue
{
    internal static string WithUnit(double value, string unit)
    {
        // Even the longest round-trip representation fits in 24 characters.
        Span<char> number = stackalloc char[32];
        value.TryFormat(number, out var length, default, CultureInfo.InvariantCulture);
        return string.Concat(number[..length], unit.AsSpan());
    }

    public override string ToString() => Value.ToString(CultureInfo.InvariantCulture);
}

public sealed record CssPercentage(double Value) : CssValue
{
    public override string ToString() => CssNumber.WithUnit(Value, "%");
}

public sealed record CssLength(double Value, CssLengthUnit Unit) : CssValue
{
    public static CssLength Zero { get; } = new(0, CssLengthUnit.Px);

    public override string ToString() => CssNumber.WithUnit(Value, Unit.ToCssText());
}

public enum CssLengthUnit
{
    // Absolute (CSS Values 4 §6.2)
    Px,
    Pt,
    Pc,
    In,
    Cm,
    Mm,
    Q,

    // Font-relative (CSS Values 4 §6.1)
    Em,
    Rem,
    Ch,
    Ex,
    Cap,
    Ic,
    Lh,
    Rlh,

    // Viewport-relative — default (CSS Values 4 §6.1.4)
    Vh,
    Vw,
    Vmin,
    Vmax,
    Vi,
    Vb,

    // Viewport-relative — small
    Svh,
    Svw,
    Svmin,
    Svmax,

    // Viewport-relative — large
    Lvh,
    Lvw,
    Lvmin,
    Lvmax,

    // Viewport-relative — dynamic
    Dvh,
    Dvw,
    Dvmin,
    Dvmax,

    // Container query units (CSS Containment 3)
    Cqw,
    Cqh,
    Cqi,
    Cqb,
    Cqmin,
    Cqmax,

    // Logical viewport units. Preserve the ordinals of the public units above.
    Svi,
    Svb,
    Lvi,
    Lvb,
    Dvi,
    Dvb,

    // Root glyph metrics (CSS Values 4 §6.1.1).
    Rex,
    Rch,
    Rcap,
    Ric,
}

public sealed record CssDimension(double Value, string Unit) : CssValue;

/// <summary>
/// Time dimension (s, ms) — CSS Values 4 §8.2.
/// </summary>
public sealed record CssTime(double Value, CssTimeUnit Unit) : CssValue
{
    public override string ToString() => Format(Value, Unit);

    internal static string Format(double value, CssTimeUnit unit)
        => CssNumber.WithUnit(value, unit == CssTimeUnit.Seconds ? "s" : "ms");

    public double InSeconds => Unit == CssTimeUnit.Seconds ? Value : Value / 1000d;
}

public enum CssTimeUnit { Seconds, Milliseconds }

/// <summary>
/// Angle dimension (deg, grad, rad, turn) — CSS Values 4 §8.1.
/// </summary>
public sealed record CssAngle(double Value, CssAngleUnit Unit) : CssValue
{
    public override string ToString() => Format(Value, Unit);

    internal static string Format(double value, CssAngleUnit unit)
        => CssNumber.WithUnit(value, unit switch
        {
            CssAngleUnit.Degrees => "deg",
            CssAngleUnit.Gradians => "grad",
            CssAngleUnit.Radians => "rad",
            CssAngleUnit.Turns => "turn",
            _ => "deg",
        });

    public double InDegrees => Unit switch
    {
        CssAngleUnit.Degrees => Value,
        CssAngleUnit.Gradians => Value * 0.9,
        CssAngleUnit.Radians => Value * 180.0 / Math.PI,
        CssAngleUnit.Turns => Value * 360.0,
        _ => Value,
    };

    public double InRadians => InDegrees * Math.PI / 180.0;
}

public enum CssAngleUnit { Degrees, Gradians, Radians, Turns }

/// <summary>
/// Frequency dimension (hz, khz) — CSS Values 4 §8.3.
/// </summary>
public sealed record CssFrequency(double Value, CssFrequencyUnit Unit) : CssValue
{
    public override string ToString() => Format(Value, Unit);

    internal static string Format(double value, CssFrequencyUnit unit)
        => CssNumber.WithUnit(value, unit == CssFrequencyUnit.Hertz ? "hz" : "khz");

    public double InHertz => Unit == CssFrequencyUnit.Hertz ? Value : Value * 1000d;
}

public enum CssFrequencyUnit { Hertz, Kilohertz }

/// <summary>
/// Resolution dimension (dpi, dpcm, dppx, x) — CSS Values 4 §8.4.
/// </summary>
public sealed record CssResolution(double Value, CssResolutionUnit Unit) : CssValue
{
    public override string ToString() => Format(Value, Unit);

    internal static string Format(double value, CssResolutionUnit unit)
        => CssNumber.WithUnit(value, unit switch
        {
            CssResolutionUnit.Dpi => "dpi",
            CssResolutionUnit.Dpcm => "dpcm",
            CssResolutionUnit.Dppx => "dppx",
            _ => "dppx",
        });

    public double InDppx => Unit switch
    {
        CssResolutionUnit.Dpi => Value / 96.0,
        CssResolutionUnit.Dpcm => Value * 2.54 / 96.0,
        CssResolutionUnit.Dppx => Value,
        _ => Value,
    };
}

public enum CssResolutionUnit { Dpi, Dpcm, Dppx }

/// <summary>
/// CSS Color value. Stores either an 8-bit sRGB representation (legacy R/G/B/A
/// for backwards compatibility) plus an optional source <see cref="ColorSpace"/>
/// with float component data. <see cref="ToSrgb"/> returns an 8-bit sRGB color
/// suitable for paint. Use <see cref="FromComponents"/> to construct from a
/// non-sRGB space.
/// </summary>
public sealed record CssColor(byte R, byte G, byte B, byte A = 255) : CssValue
{
    public static CssColor Transparent { get; } = new(0, 0, 0, 0);

    public static CssColor Black { get; } = new(0, 0, 0);

    /// <summary>Color space the original value was authored in.</summary>
    public ColorSpace Space { get; init; } = ColorSpace.Srgb;

    /// <summary>Native-range component values (NaN means "none" per Color 4 §4.4).</summary>
    public double C1 { get; init; }

    public double C2 { get; init; }

    public double C3 { get; init; }

    /// <summary>Alpha 0..1. NaN means "none".</summary>
    public double AlphaF { get; init; } = 1.0;

    /// <summary>Returns true if the color was specified using a non-sRGB space and
    /// retains its full-precision components.</summary>
    public bool HasWideGamutData => Space != ColorSpace.Srgb || double.IsNaN(C1) || double.IsNaN(C2) || double.IsNaN(C3) || double.IsNaN(AlphaF);

    /// <summary>True for an sRGB color written as <c>color(srgb …)</c> or mixed
    /// in the <c>srgb</c> space, which serializes in the <c>color()</c> form
    /// rather than the legacy <c>rgb()</c> form. It also marks mixed HSL
    /// and HWB colors for full-precision serialization.</summary>
    public bool IsColorFunction { get; init; }

    /// <summary>The computed-value serialization (CSS Color 4 §15, CSSOM
    /// "serialize a CSS component value").</summary>
    public override string ToString() => ColorSerializer.Serialize(this);

    /// <summary>Construct from float sRGB components in 0..1, with metadata.
    /// NaN components are preserved (representing CSS "none").</summary>
    public static CssColor FromSrgb(double r, double g, double b, double a = 1.0)
    {
        var (br, bg, bb, ba) = ClampToBytes(r, g, b, a);
        return new CssColor(br, bg, bb, ba)
        {
            Space = ColorSpace.Srgb,
            C1 = r,
            C2 = g,
            C3 = b,
            AlphaF = a,
        };
    }

    /// <summary>Construct from native-space components, preserving them while
    /// also computing an 8-bit sRGB fallback for direct paint use. Out-of-gamut
    /// colors are mapped via <see cref="GamutMapper"/> (Color 4 §13.1 chroma
    /// reduction in Oklch).</summary>
    public static CssColor FromComponents(ColorSpace space, double c1, double c2, double c3, double alpha = 1.0)
    {
        // For "none" components (NaN), treat as 0 for conversion purposes per Color 4 §4.4.
        var s1 = double.IsNaN(c1) ? 0 : c1;
        var s2 = double.IsNaN(c2) ? 0 : c2;
        var s3 = double.IsNaN(c3) ? 0 : c3;
        var sa = double.IsNaN(alpha) ? 0 : alpha;
        var (r, g, b) = GamutMapper.MapToSrgb(space, s1, s2, s3);
        var (br, bg, bb, ba) = ClampToBytes(r, g, b, sa);
        return new CssColor(br, bg, bb, ba)
        {
            Space = space,
            C1 = c1,
            C2 = c2,
            C3 = c3,
            AlphaF = alpha,
            IsColorFunction = space == ColorSpace.Srgb,
        };
    }

    /// <summary>Return an 8-bit sRGB representation, performing Color 4 §13.1
    /// chroma-reduction gamut mapping for wide-gamut authored colors.</summary>
    public CssColor ToSrgb()
    {
        if (!HasWideGamutData)
        {
            return new CssColor(R, G, B, A);
        }

        var s1 = double.IsNaN(C1) ? 0 : C1;
        var s2 = double.IsNaN(C2) ? 0 : C2;
        var s3 = double.IsNaN(C3) ? 0 : C3;
        var sa = double.IsNaN(AlphaF) ? 0 : AlphaF;
        var (r, g, b) = GamutMapper.MapToSrgb(Space, s1, s2, s3);
        var (br, bg, bb, ba) = ClampToBytes(r, g, b, sa);
        return new CssColor(br, bg, bb, ba) { Space = ColorSpace.Srgb };
    }

    private static (byte, byte, byte, byte) ClampToBytes(double r, double g, double b, double a)
    {
        static byte Bite(double v) => double.IsNaN(v) ? (byte)0 : (byte)Math.Round(Math.Clamp(v, 0.0, 1.0) * 255.0, MidpointRounding.AwayFromZero);
        return (Bite(r), Bite(g), Bite(b), Bite(a));
    }
}

/// <summary>
/// Color spaces recognized by CSS Color 4 / 5. The space determines how the
/// component values C1/C2/C3 are interpreted on <see cref="CssColor"/>.
/// </summary>
public enum ColorSpace
{
    Srgb,
    SrgbLinear,
    DisplayP3,
    A98Rgb,
    Rec2020,
    ProphotoRgb,
    XyzD50,
    XyzD65,
    Lab,
    Lch,
    Oklab,
    Oklch,
    Hsl,
    Hwb,
    DisplayP3Linear,
}

public sealed record CssString(string Value) : CssValue;

public sealed record CssUrl(string Value) : CssValue;

public sealed record CssFunctionValue(string Name, IReadOnlyList<CssValue> Arguments) : CssValue;

public sealed record CssValueList(IReadOnlyList<CssValue> Values) : CssValue;

/// <summary>
/// One text shadow in CSS pixels. A missing color means currentcolor.
/// </summary>
public sealed record CssTextShadowLayer(double OffsetX, double OffsetY, double Blur, CssColor? Color)
{
    public double Spread { get; init; }

    public bool Inset { get; init; }

    internal CssColorExpression? Expression { get; init; }

    public CssColor ResolveColor(CssColor currentColor)
        => Color ?? Expression?.Compute(currentColor: currentColor) as CssColor ?? currentColor;
}

/// <summary>
/// A typed <c>text-shadow</c> value — an ordered list of shadow layers painted
/// back-to-front (first layer on top), per CSS Text Decoration 3 §5. The keyword
/// <c>none</c> parses to an empty layer list.
/// </summary>
public sealed record CssTextShadow(IReadOnlyList<CssTextShadowLayer> Layers) : CssValue
{
    public static CssTextShadow None { get; } = new([]);

    internal CssTextShadow WithCurrentColor(CssColor color)
    {
        CssTextShadowLayer[]? layers = null;
        for (var i = 0; i < Layers.Count; i++)
        {
            var layer = Layers[i];
            if (layer.Color is null)
            {
                (layers ??= [.. Layers])[i] = layer with { Color = layer.ResolveColor(color), Expression = null };
            }
        }
        return layers is null ? this : new CssTextShadow(layers);
    }
}

public sealed record CssVarReference(string Name, CssValue? Fallback) : CssValue;

/// <summary>
/// The pending-substitution value of one longhand set by a declaration whose
/// value contains an arbitrary substitution function (CSS Variables 1
/// §3, §3.7). <see cref="Property"/> is the declared property name, lowercase,
/// and <see cref="Values"/> its unparsed tokens; every longhand of one
/// declaration shares the same list. The cascade substitutes the tokens at
/// computed-value time and only then parses the declaration.
/// </summary>
public sealed record CssPendingSubstitution(
    string Property,
    IReadOnlyList<Parser.CssComponentValue> Values,
    Properties.PropertyId Longhand) : CssValue
{
    internal Starling.Url.Url? BaseUrl { get; init; }

    internal bool UserAgent { get; init; }
}

/// <summary>
/// A math function whose arguments contain <c>var()</c>, <c>env()</c> or
/// <c>attr()</c>, from <see cref="CssValueParser"/>. Its value is unknown until
/// substitution, so the function keeps its component values unparsed.
/// </summary>
public sealed record CssUnsubstitutedMath(Parser.CssFunction Function) : CssValue;

/// <summary>
/// A color function whose arguments contain <c>var()</c>, <c>env()</c> or
/// <c>attr()</c>, from <see cref="CssValueParser"/>. Its value is unknown until
/// substitution, so the function keeps its component values unparsed.
/// </summary>
public sealed record CssUnsubstitutedColor(Parser.CssFunction Function) : CssValue;

/// <summary>
/// env(name indices*, fallback?) per CSS Environment Variables 1 §3. The cascade
/// substitutes it at computed-value time. <see cref="IndexCount"/> is the number
/// of components after the name in the first argument.
/// </summary>
public sealed record CssEnvReference(string Name, CssValue? Fallback, int IndexCount = 0) : CssValue;

/// <summary>
/// attr(name [type-or-unit] [, fallback]) per CSS Values 4 §11.2. Resolution
/// happens when the value is attached to an element with attributes.
/// </summary>
public sealed record CssAttrReference(string AttrName, string? TypeOrUnit, CssValue? Fallback) : CssValue
{
    /// <summary>The declared namespace prefix, or null for the null namespace.</summary>
    public string? Prefix { get; init; }

    public CssValue? Resolve(Func<string, string?> lookup) => AttrResolver.Resolve(this, lookup);
}

/// <summary>
/// A symbolic calc()/min()/max()/clamp()/round()/mod()/rem()/trig/exp/etc.
/// expression that could not be fully reduced at parse time. The
/// <see cref="Expression"/> is the simplified tree; call <c>Resolve(...)</c>
/// to finalize once viewport, em, percentage bases are known.
/// </summary>
public sealed record CssCalc(CalcNode Expression) : CssValue
{
    // A mixed sum has the same components in either authored order. Keep
    // its percentage unresolved until layout supplies the basis.
    internal bool TryLengthPercentage(out (double Px, double Percent) components)
    {
        if (Expression is CalcBinary { Op: CalcOperator.Add or CalcOperator.Subtract } sum)
        {
            var sign = sum.Op == CalcOperator.Add ? 1 : -1;
            if (sum.Left is CalcPercentage a && sum.Right is CalcLength { Unit: CssLengthUnit.Px } b)
            {
                components = (sign * b.Value, a.Value);
                return true;
            }
            if (sum.Left is CalcLength { Unit: CssLengthUnit.Px } c && sum.Right is CalcPercentage d)
            {
                components = (c.Value, sign * d.Value);
                return true;
            }
        }

        components = default;
        return false;
    }

    public override string ToString() => Expression switch
    {
        CalcFunction { Name: "calc-mix" or "random" } function => Cssom.CalculationText.Serialize(function),
        CalcBinary or CalcNegate => "calc" + Expression,
        _ => "calc(" + Expression + ")",
    };

    public CssValue Resolve(CssResolutionContext ctx) => CssCalcResolver.Resolve(this, ctx);
}

/// <summary>Base of the calc() expression tree (CSS Values 4 §10).</summary>
public abstract record CalcNode
{
    public abstract NumericType Type { get; }
}

public sealed record CalcNumber(double Value) : CalcNode
{
    public override NumericType Type => NumericType.Number;
    public override string ToString() => Value.ToString(CultureInfo.InvariantCulture);
}

public sealed record CalcLength(double Value, CssLengthUnit Unit) : CalcNode
{
    public override NumericType Type => NumericType.Length;
    public override string ToString() => CssNumber.WithUnit(Value, Unit.ToCssText());
}

public sealed record CalcPercentage(double Value) : CalcNode
{
    public override NumericType Type => NumericType.Percentage;
    public override string ToString() => CssNumber.WithUnit(Value, "%");
}

public sealed record CalcAngle(double Value, CssAngleUnit Unit) : CalcNode
{
    public override NumericType Type => NumericType.Angle;
    public override string ToString() => CssAngle.Format(Value, Unit);
}

public sealed record CalcTime(double Value, CssTimeUnit Unit) : CalcNode
{
    public override NumericType Type => NumericType.Time;
    public override string ToString() => CssTime.Format(Value, Unit);
}

public sealed record CalcFrequency(double Value, CssFrequencyUnit Unit) : CalcNode
{
    public override NumericType Type => NumericType.Frequency;
    public override string ToString() => CssFrequency.Format(Value, Unit);
}

public sealed record CalcResolution(double Value, CssResolutionUnit Unit) : CalcNode
{
    public override NumericType Type => NumericType.Resolution;
    public override string ToString() => CssResolution.Format(Value, Unit);
}

public enum CalcOperator { Add, Subtract, Multiply, Divide }

public sealed record CalcBinary(CalcOperator Op, CalcNode Left, CalcNode Right, NumericType ResultType) : CalcNode
{
    public override NumericType Type => ResultType;
    public override string ToString()
    {
        var op = Op switch
        {
            CalcOperator.Add => " + ",
            CalcOperator.Subtract => " - ",
            CalcOperator.Multiply => " * ",
            CalcOperator.Divide => " / ",
            _ => " ? ",
        };
        return "(" + Left + op + Right + ")";
    }
}

public sealed record CalcNegate(CalcNode Operand) : CalcNode
{
    public override NumericType Type => Operand.Type;
    public override string ToString() => "(-" + Operand + ")";
}

public sealed record CalcFunction(string Name, IReadOnlyList<CalcNode> Arguments, NumericType ResultType) : CalcNode
{
    public override NumericType Type => ResultType;
    public override string ToString()
        => Name is "calc-mix" or "random" ? Cssom.CalculationText.Serialize(this)
            : Name + "(" + string.Join(", ", Arguments.Select(a => a.ToString())) + ")";
}

/// <summary>
/// Per Values 4 §10.2 — a coarse numeric type system for calc() result typing.
/// LengthPercentage represents a calc tree that mixes lengths and percentages
/// and therefore can only be resolved against a length percentage basis.
/// </summary>
public enum NumericType
{
    Number,
    Length,
    Percentage,
    LengthPercentage,
    Angle,
    Time,
    Frequency,
    Resolution,
    Flex,
    Unknown,
}

public static class CssLengthUnitExtensions
{
    internal static bool TryParse(string name, out CssLengthUnit unit)
    {
        unit = default;
        if (name.Length is 0 or > 5)
        {
            return false;
        }
#if STARLING_BLOOD_ENGINE
        if (Starling.Codecs.BloodNative.CssLengthUnit(name) is { } kind)
        {
            unit = (CssLengthUnit)(kind - 1);
            return true;
        }
#endif
        // Enum.TryParse also accepts numbers, whitespace and comma lists.
        foreach (var c in name)
        {
            if (!char.IsAsciiLetter(c))
            {
                return false;
            }
        }
        return Enum.TryParse(name, ignoreCase: true, out unit);
    }

    public static string ToCssText(this CssLengthUnit unit)
        => unit switch
        {
            CssLengthUnit.Px => "px",
            CssLengthUnit.Em => "em",
            CssLengthUnit.Rem => "rem",
            CssLengthUnit.Vh => "vh",
            CssLengthUnit.Vw => "vw",
            CssLengthUnit.Vmin => "vmin",
            CssLengthUnit.Vmax => "vmax",
            CssLengthUnit.Vi => "vi",
            CssLengthUnit.Vb => "vb",
            CssLengthUnit.Pt => "pt",
            CssLengthUnit.Pc => "pc",
            CssLengthUnit.In => "in",
            CssLengthUnit.Cm => "cm",
            CssLengthUnit.Mm => "mm",
            CssLengthUnit.Ch => "ch",
            CssLengthUnit.Ex => "ex",
            CssLengthUnit.Cap => "cap",
            CssLengthUnit.Ic => "ic",
            CssLengthUnit.Lh => "lh",
            CssLengthUnit.Rlh => "rlh",
            CssLengthUnit.Rex => "rex",
            CssLengthUnit.Rch => "rch",
            CssLengthUnit.Rcap => "rcap",
            CssLengthUnit.Ric => "ric",
            CssLengthUnit.Q => "q",
            CssLengthUnit.Svh => "svh",
            CssLengthUnit.Svw => "svw",
            CssLengthUnit.Svi => "svi",
            CssLengthUnit.Svb => "svb",
            CssLengthUnit.Svmin => "svmin",
            CssLengthUnit.Svmax => "svmax",
            CssLengthUnit.Lvh => "lvh",
            CssLengthUnit.Lvw => "lvw",
            CssLengthUnit.Lvi => "lvi",
            CssLengthUnit.Lvb => "lvb",
            CssLengthUnit.Lvmin => "lvmin",
            CssLengthUnit.Lvmax => "lvmax",
            CssLengthUnit.Dvh => "dvh",
            CssLengthUnit.Dvw => "dvw",
            CssLengthUnit.Dvi => "dvi",
            CssLengthUnit.Dvb => "dvb",
            CssLengthUnit.Dvmin => "dvmin",
            CssLengthUnit.Dvmax => "dvmax",
            CssLengthUnit.Cqw => "cqw",
            CssLengthUnit.Cqh => "cqh",
            CssLengthUnit.Cqi => "cqi",
            CssLengthUnit.Cqb => "cqb",
            CssLengthUnit.Cqmin => "cqmin",
            CssLengthUnit.Cqmax => "cqmax",
            _ => unit.ToString().ToLowerInvariant(),
        };

    /// <summary>True if the unit can be converted to px without external context
    /// (font-size, viewport, container).</summary>
    public static bool IsAbsolute(this CssLengthUnit unit)
        => unit is CssLengthUnit.Px or CssLengthUnit.Pt or CssLengthUnit.Pc
            or CssLengthUnit.In or CssLengthUnit.Cm or CssLengthUnit.Mm or CssLengthUnit.Q;

    /// <summary>Convert an absolute-unit length value to px. Throws for relative units.</summary>
    public static double AbsoluteToPx(this CssLengthUnit unit, double value)
        => unit switch
        {
            CssLengthUnit.Px => value,
            CssLengthUnit.Pt => value * 4d / 3d,
            CssLengthUnit.Pc => value * 16d,
            CssLengthUnit.In => value * 96d,
            CssLengthUnit.Cm => value * 96d / 2.54d,
            CssLengthUnit.Mm => value * 96d / 25.4d,
            CssLengthUnit.Q => value * 96d / 101.6d,
            _ => throw new InvalidOperationException($"Unit {unit} is not absolute."),
        };
}
