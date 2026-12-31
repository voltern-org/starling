// SPDX-License-Identifier: Apache-2.0
using System.Globalization;
using System.Text;

namespace Starling.Css.Values;

/// <summary>CSS Backgrounds 3 §6.5: how an edge or middle slice fills its region on one axis.</summary>
public enum BorderImageRepeatStyle
{
    Stretch,
    Repeat,
    Round,
    Space,
}

/// <summary><c>border-image-repeat</c>: the horizontal and the vertical style.</summary>
public readonly record struct BorderImageRepeat(BorderImageRepeatStyle Horizontal, BorderImageRepeatStyle Vertical)
{
    public static BorderImageRepeat Initial { get; } = new(BorderImageRepeatStyle.Stretch, BorderImageRepeatStyle.Stretch);
}

/// <summary>A value per side, in top, right, bottom, left order.</summary>
public readonly record struct BorderImageSides<T>(T Top, T Right, T Bottom, T Left)
    where T : struct
{
    public static BorderImageSides<T> All(T value) => new(value, value, value, value);
}

/// <summary>One <c>border-image-slice</c> offset: image pixels or a percentage of the image size.</summary>
public readonly record struct BorderImageNumberOrPercentage
{
    private readonly bool _isPercentage;

    private BorderImageNumberOrPercentage(double value, bool isPercentage)
    {
        Value = value;
        _isPercentage = isPercentage;
    }

    public double Value { get; }

    public static BorderImageNumberOrPercentage Number(double value) => new(value, false);

    public static BorderImageNumberOrPercentage Percentage(double value) => new(value, true);

    /// <summary>The offset in image units for an image <paramref name="size"/> long on this axis.</summary>
    public double Resolve(double size) => _isPercentage ? Value / 100d * size : Value;

    public CssValue ToCssValue() => _isPercentage ? new CssPercentage(Value) : new CssNumber(Value);

    internal bool SameKind(BorderImageNumberOrPercentage other) => _isPercentage == other._isPercentage;

    internal BorderImageNumberOrPercentage WithValue(double value) => new(value, _isPercentage);
}

/// <summary>
/// One <c>border-image-width</c> value: <c>auto</c> (the slice size), a
/// multiple of the border width, or a length-percentage of the border image area.
/// </summary>
public readonly record struct BorderImageWidthValue
{
    private readonly Kind _kind;

    private BorderImageWidthValue(Kind kind, double number, LinearLengthPercentage length)
    {
        _kind = kind;
        Multiple = number;
        Length = length;
    }

    private enum Kind
    {
        Auto,
        Number,
        Length,
    }

    public static BorderImageWidthValue Auto { get; } = new(Kind.Auto, 0, default);

    public bool IsAuto => _kind == Kind.Auto;

    private double Multiple { get; }

    private LinearLengthPercentage Length { get; }

    public static BorderImageWidthValue Number(double multiple) => new(Kind.Number, multiple, default);

    public static BorderImageWidthValue LengthPercentage(LinearLengthPercentage length) => new(Kind.Length, 0, length);

    /// <summary>
    /// The used width in px. <paramref name="borderWidth"/> is the side's
    /// border width, <paramref name="areaSize"/> the border image area on this
    /// axis and <paramref name="sliceSize"/> the side's scaled slice, which
    /// <c>auto</c> takes.
    /// </summary>
    public double Resolve(double borderWidth, double areaSize, double sliceSize) => _kind switch
    {
        Kind.Number => Multiple * borderWidth,
        Kind.Length => Math.Max(0, Length.Resolve(areaSize)),
        _ => sliceSize,
    };

    public CssValue ToCssValue() => _kind switch
    {
        Kind.Number => new CssNumber(Multiple),
        Kind.Length => Length.ToCssValue(),
        _ => new CssKeyword("auto"),
    };

    internal bool SameKind(BorderImageWidthValue other) => _kind == other._kind;

    internal BorderImageWidthValue Combine(BorderImageWidthValue other, double? progress) => _kind switch
    {
        Kind.Number => Number(CssBorderImage.CombineNumber(Multiple, other.Multiple, progress)),
        Kind.Length => LengthPercentage(CssNumericInterpolation.CombineLengthPercentage(
            Length, other.Length, progress, signed: false)),
        _ => Auto,
    };
}

/// <summary>One <c>border-image-outset</c> value: a multiple of the border width or a length.</summary>
public readonly record struct BorderImageOutsetValue
{
    private readonly bool _isLength;

    private BorderImageOutsetValue(double value, bool isLength)
    {
        Value = value;
        _isLength = isLength;
    }

    public double Value { get; }

    public static BorderImageOutsetValue Number(double multiple) => new(multiple, false);

    public static BorderImageOutsetValue Px(double px) => new(px, true);

    /// <summary>The used outset in px for a side whose border width is <paramref name="borderWidth"/>.</summary>
    public double Resolve(double borderWidth) => _isLength ? Value : Value * borderWidth;

    public CssValue ToCssValue() => _isLength ? new CssLength(Value, CssLengthUnit.Px) : new CssNumber(Value);

    internal bool SameKind(BorderImageOutsetValue other) => _isLength == other._isLength;

    internal BorderImageOutsetValue WithValue(double value) => new(value, _isLength);
}

/// <summary><c>border-image-slice</c>: four inward offsets and whether the middle paints.</summary>
public readonly record struct BorderImageSlice(BorderImageSides<BorderImageNumberOrPercentage> Sides, bool Fill)
{
    public static BorderImageSlice Initial { get; } = new(BorderImageSides<BorderImageNumberOrPercentage>.All(BorderImageNumberOrPercentage.Percentage(100)), false);
}

/// <summary>A painted border image: the computed <c>border-image-*</c> longhands with an image source.</summary>
public sealed record BorderImage(
    BackgroundImage Source,
    BorderImageSlice Slice,
    BorderImageSides<BorderImageWidthValue> Width,
    BorderImageSides<BorderImageOutsetValue> Outset,
    BorderImageRepeat Repeat);

/// <summary>
/// Parses and serializes the <c>border-image</c> shorthand and longhands
/// (CSS Backgrounds 3 §6). The cascade stores each longhand in its shortest
/// form as plain values; <see cref="Resolve"/> turns them into a
/// <see cref="BorderImage"/>.
/// </summary>
public static class CssBorderImage
{
    public static BorderImageSides<BorderImageWidthValue> InitialWidth { get; } = BorderImageSides<BorderImageWidthValue>.All(BorderImageWidthValue.Number(1));

    public static BorderImageSides<BorderImageOutsetValue> InitialOutset { get; } = BorderImageSides<BorderImageOutsetValue>.All(BorderImageOutsetValue.Number(0));

    /// <summary>The typed border image, or null when the source is <c>none</c> or not an image.</summary>
    public static BorderImage? Resolve(CssValue? source, CssValue? slice, CssValue? width, CssValue? outset, CssValue? repeat)
    {
        if (!TryParseSource(Parts(source), out var image) || image is BackgroundImage.None)
        {
            return null;
        }

        return new BorderImage(
            image,
            TryParseSlice(Parts(slice), out var s) ? s : BorderImageSlice.Initial,
            TryParseWidth(Parts(width), out var w) ? w : InitialWidth,
            TryParseOutset(Parts(outset), out var o) ? o : InitialOutset,
            TryParseRepeat(Parts(repeat), out var r) ? r : BorderImageRepeat.Initial);
    }

    /// <summary><c>none | &lt;image&gt;</c>.</summary>
    public static bool TryParseSource(IReadOnlyList<CssValue> parts, out BackgroundImage image)
    {
        image = BackgroundImage.None.Instance;
        if (parts.Count != 1)
        {
            return false;
        }

        if (parts[0] is CssKeyword { Name: "none" })
        {
            return true;
        }

        image = CssBackground.ParseImages(parts[0]) is [var only] ? only : BackgroundImage.None.Instance;
        return image is not BackgroundImage.None;
    }

    internal static CssValue ComputeSlice(CssValue value, CssResolutionContext context)
    {
        if (value is not CssValueList list)
        {
            return ComputePart(value, context);
        }
        CssValue[]? changed = null;
        for (var i = 0; i < list.Values.Count; i++)
        {
            var next = ComputePart(list.Values[i], context);
            if (!ReferenceEquals(list.Values[i], next))
            {
                (changed ??= [.. list.Values])[i] = next;
            }
        }
        return changed is null ? value : new CssValueList(changed);

        static CssValue ComputePart(CssValue part, CssResolutionContext context)
        {
            var computed = part is CssCalc ? CssCalcResolver.Resolve(part, context.WithNumericPercentages()) : part;
            return computed switch
            {
                CssNumber { Value: < 0 } => new CssNumber(0),
                CssPercentage { Value: < 0 } => new CssPercentage(0),
                _ => computed,
            };
        }
    }

    private static bool SliceMember(CssValue value)
        => value is CssNumber or CssPercentage or CssKeyword { Name: "fill" }
            or CssCalc { Expression.Type: NumericType.Percentage or NumericType.Number };

    // Validate the number and percentage positions without evaluating a
    // calculation. Its result is clamped after substitution on each element.
    private static bool ValidSlice(IReadOnlyList<CssValue> parts)
    {
        CssValue[]? checkedParts = null;
        for (var i = 0; i < parts.Count; i++)
        {
            if (parts[i] is CssCalc && SliceMember(parts[i]))
            {
                (checkedParts ??= [.. parts])[i] = new CssNumber(0);
            }
        }
        return TryParseSlice(checkedParts ?? parts, out _);
    }

    /// <summary><c>[&lt;number [0,∞]&gt; | &lt;percentage [0,∞]&gt;]{1,4} &amp;&amp; fill?</c>.</summary>
    public static bool TryParseSlice(IReadOnlyList<CssValue> parts, out BorderImageSlice slice)
    {
        slice = BorderImageSlice.Initial;
        var fill = false;
        var fillSeen = false;
        Span<BorderImageNumberOrPercentage> values = stackalloc BorderImageNumberOrPercentage[4];
        var count = 0;
        var numbersEnded = false;
        foreach (var part in parts)
        {
            switch (part)
            {
                case CssKeyword { Name: "fill" } when !fillSeen:
                    fill = fillSeen = true;
                    numbersEnded = count > 0;
                    break;
                case CssNumber { Value: >= 0 } n when count < 4 && !numbersEnded:
                    values[count++] = BorderImageNumberOrPercentage.Number(n.Value);
                    break;
                case CssPercentage { Value: >= 0 } p when count < 4 && !numbersEnded:
                    values[count++] = BorderImageNumberOrPercentage.Percentage(p.Value);
                    break;
                default:
                    return false;
            }
        }

        if (count == 0)
        {
            return false;
        }

        slice = new BorderImageSlice(Expand(values[..count]), fill);
        return true;
    }

    /// <summary><c>[&lt;length-percentage [0,∞]&gt; | &lt;number [0,∞]&gt; | auto]{1,4}</c>.</summary>
    public static bool TryParseWidth(IReadOnlyList<CssValue> parts, out BorderImageSides<BorderImageWidthValue> width)
    {
        width = InitialWidth;
        if (parts.Count is < 1 or > 4)
        {
            return false;
        }

        Span<BorderImageWidthValue> values = stackalloc BorderImageWidthValue[4];
        for (var i = 0; i < parts.Count; i++)
        {
            switch (parts[i])
            {
                case CssKeyword { Name: "auto" }:
                    values[i] = BorderImageWidthValue.Auto;
                    break;
                case CssNumber { Value: >= 0 } n:
                    values[i] = BorderImageWidthValue.Number(n.Value);
                    break;
                case var other when IsNonNegativeLengthPercentage(other, allowPercentage: true, out var length):
                    values[i] = BorderImageWidthValue.LengthPercentage(length);
                    break;
                default:
                    return false;
            }
        }

        width = Expand(values[..parts.Count]);
        return true;
    }

    /// <summary><c>[&lt;length [0,∞]&gt; | &lt;number [0,∞]&gt;]{1,4}</c>.</summary>
    public static bool TryParseOutset(IReadOnlyList<CssValue> parts, out BorderImageSides<BorderImageOutsetValue> outset)
    {
        outset = InitialOutset;
        if (parts.Count is < 1 or > 4)
        {
            return false;
        }

        Span<BorderImageOutsetValue> values = stackalloc BorderImageOutsetValue[4];
        for (var i = 0; i < parts.Count; i++)
        {
            switch (parts[i])
            {
                case CssNumber { Value: >= 0 } n:
                    values[i] = BorderImageOutsetValue.Number(n.Value);
                    break;
                case var other when IsNonNegativeLengthPercentage(other, allowPercentage: false, out var length):
                    values[i] = BorderImageOutsetValue.Px(length.Px);
                    break;
                default:
                    return false;
            }
        }

        outset = Expand(values[..parts.Count]);
        return true;
    }

    /// <summary><c>[stretch | repeat | round | space]{1,2}</c>.</summary>
    public static bool TryParseRepeat(IReadOnlyList<CssValue> parts, out BorderImageRepeat repeat)
    {
        repeat = BorderImageRepeat.Initial;
        if (parts.Count is < 1 or > 2 || RepeatStyle(parts[0]) is not { } horizontal)
        {
            return false;
        }

        var vertical = horizontal;
        if (parts.Count == 2)
        {
            if (RepeatStyle(parts[1]) is not { } second)
            {
                return false;
            }

            vertical = second;
        }

        repeat = new BorderImageRepeat(horizontal, vertical);
        return true;
    }

    /// <summary>
    /// The <c>border-image</c> shorthand:
    /// <c>&lt;source&gt; || &lt;slice&gt; [ / &lt;width&gt; | / &lt;width&gt;? / &lt;outset&gt; ]? || &lt;repeat&gt;</c>.
    /// Each longhand the value leaves out takes its initial value.
    /// </summary>
    public static bool TryParseShorthand(IReadOnlyList<CssValue> values, out BorderImageShorthand result)
    {
        result = default;
        CssValue? source = null;
        CssValue? slice = null;
        CssValue? width = null;
        CssValue? outset = null;
        CssValue? repeat = null;
        var i = 0;
        while (i < values.Count)
        {
            var value = values[i];
            if (source is null && (value is CssKeyword { Name: "none" } || IsImage(value)))
            {
                source = value;
                i++;
                continue;
            }

            if (repeat is null && RepeatStyle(value) is not null)
            {
                var end = i + 1;
                if (end < values.Count && RepeatStyle(values[end]) is not null)
                {
                    end++;
                }

                repeat = Group(values, i, end);
                i = end;
                continue;
            }

            if (slice is null && SliceMember(value))
            {
                var end = i;
                while (end < values.Count && SliceMember(values[end]))
                {
                    end++;
                }

                slice = Group(values, i, end);
                if (!ValidSlice(Parts(slice)))
                {
                    return false;
                }

                i = end;
                if (i < values.Count && IsSlash(values[i]))
                {
                    i++;
                    var widthEnd = NextSlashOrEnd(values, i, out var stoppedAtSlash);
                    if (widthEnd > i)
                    {
                        width = Group(values, i, widthEnd);
                        if (!TryParseWidth(ForValidation(Parts(width)), out _))
                        {
                            return false;
                        }
                    }
                    else if (!stoppedAtSlash)
                    {
                        return false;
                    }

                    i = widthEnd;
                    if (stoppedAtSlash)
                    {
                        i++;
                        var outsetEnd = NextSlashOrEnd(values, i, out var secondSlash);
                        if (secondSlash || outsetEnd == i)
                        {
                            return false;
                        }

                        outset = Group(values, i, outsetEnd);
                        if (!TryParseOutset(ForValidation(Parts(outset)), out _))
                        {
                            return false;
                        }

                        i = outsetEnd;
                    }
                }

                continue;
            }

            return false;
        }

        result = new BorderImageShorthand(
            source ?? Properties.PropertyRegistry.InitialValue(Properties.PropertyId.BorderImageSource),
            slice ?? Properties.PropertyRegistry.InitialValue(Properties.PropertyId.BorderImageSlice),
            width ?? Properties.PropertyRegistry.InitialValue(Properties.PropertyId.BorderImageWidth),
            outset ?? Properties.PropertyRegistry.InitialValue(Properties.PropertyId.BorderImageOutset),
            repeat ?? Properties.PropertyRegistry.InitialValue(Properties.PropertyId.BorderImageRepeat));
        return true;
    }

    /// <summary>True when <paramref name="parts"/> is a valid value of the longhand <paramref name="property"/>.</summary>
    public static bool IsValid(Properties.PropertyId property, IReadOnlyList<CssValue> parts) => property switch
    {
        Properties.PropertyId.BorderImageSource => parts is [var source] && CssBackground.IsImageChoice(source)
            || TryParseSource(parts, out _),
        Properties.PropertyId.BorderImageSlice => ValidSlice(parts),
        Properties.PropertyId.BorderImageWidth => TryParseWidth(ForValidation(parts), out _),
        Properties.PropertyId.BorderImageOutset => TryParseOutset(ForValidation(parts), out _),
        Properties.PropertyId.BorderImageRepeat => TryParseRepeat(parts, out _),
        _ => true,
    };

    // A specified value may hold relative units, which only the element's
    // computed style resolves. Validation resolves them against the default
    // context, only to check their sign and type, and keeps no result.
    private static List<CssValue> ForValidation(IReadOnlyList<CssValue> parts)
        => [.. parts.Select(part => CssCalcResolver.Resolve(part, CssResolutionContext.Default))];

    // ---- computed values ----------------------------------------------------

    public static CssValue ToCssValue(BorderImageSlice slice)
    {
        var sides = Shortest(slice.Sides, static v => v.ToCssValue());
        if (!slice.Fill)
        {
            return sides;
        }

        var parts = sides is CssValueList list ? new List<CssValue>(list.Values) : [sides];
        parts.Add(new CssKeyword("fill"));
        return new CssValueList(parts);
    }

    public static CssValue ToCssValue(BorderImageSides<BorderImageWidthValue> width) => Shortest(width, static v => v.ToCssValue());

    public static CssValue ToCssValue(BorderImageSides<BorderImageOutsetValue> outset) => Shortest(outset, static v => v.ToCssValue());

    public static CssValue ToCssValue(BorderImageRepeat repeat)
        => repeat.Horizontal == repeat.Vertical
            ? new CssKeyword(Keyword(repeat.Horizontal))
            : new CssValueList([new CssKeyword(Keyword(repeat.Horizontal)), new CssKeyword(Keyword(repeat.Vertical))]);

    /// <summary>The resolved value of a <c>border-image-*</c> longhand (CSSOM §9), or null when it does not parse.</summary>
    public static string? Serialize(Properties.PropertyId property, CssValue value)
    {
        var parts = Parts(value);
        switch (property)
        {
            case Properties.PropertyId.BorderImageSource:
                return !TryParseSource(parts, out var image) ? null
                    : image is BackgroundImage.None ? "none" : CssBackground.SerializeImages(parts[0]);
            case Properties.PropertyId.BorderImageSlice:
                return TryParseSlice(parts, out var slice) ? Text(ToCssValue(slice)) : null;
            case Properties.PropertyId.BorderImageWidth:
                return TryParseWidth(parts, out var width) ? Text(ToCssValue(width)) : null;
            case Properties.PropertyId.BorderImageOutset:
                return TryParseOutset(parts, out var outset) ? Text(ToCssValue(outset)) : null;
            case Properties.PropertyId.BorderImageRepeat:
                return TryParseRepeat(parts, out var repeat) ? Text(ToCssValue(repeat)) : null;
            default:
                return null;
        }
    }

    // ---- interpolation (CSS Backgrounds 3 §6: by computed value) -----------

    /// <summary>The slice <paramref name="progress"/> of the way from <paramref name="from"/>, or null when the pair only switches discretely.</summary>
    public static CssValue? InterpolateSlice(CssValue from, CssValue to, double progress)
        => CombineSlice(from, to, progress);

    /// <inheritdoc cref="InterpolateSlice"/>
    public static CssValue? InterpolateWidth(CssValue from, CssValue to, double progress)
        => CombineWidth(from, to, progress);

    /// <inheritdoc cref="InterpolateSlice"/>
    public static CssValue? InterpolateOutset(CssValue from, CssValue to, double progress)
        => CombineOutset(from, to, progress);

    // A null progress adds corresponding sides after expanding the shorthand.
    internal static CssValue? CombineSlice(CssValue from, CssValue to, double? progress)
    {
        if (!TryParseSlice(Parts(from), out var a) || !TryParseSlice(Parts(to), out var b) || a.Fill != b.Fill
            || !SameKinds(a.Sides, b.Sides, static (x, y) => x.SameKind(y)))
        {
            return null;
        }

        return ToCssValue(new BorderImageSlice(
            Map(a.Sides, b.Sides, progress, static (x, y, t) => x.WithValue(CombineNumber(x.Value, y.Value, t))),
            a.Fill));
    }

    internal static CssValue? CombineWidth(CssValue from, CssValue to, double? progress)
    {
        if (!TryParseWidth(Parts(from), out var a) || !TryParseWidth(Parts(to), out var b)
            || !SameKinds(a, b, static (x, y) => x.SameKind(y)))
        {
            return null;
        }

        return ToCssValue(Map(a, b, progress, static (x, y, t) => x.Combine(y, t)));
    }

    internal static CssValue? CombineOutset(CssValue from, CssValue to, double? progress)
    {
        if (!TryParseOutset(Parts(from), out var a) || !TryParseOutset(Parts(to), out var b)
            || !SameKinds(a, b, static (x, y) => x.SameKind(y)))
        {
            return null;
        }

        return ToCssValue(Map(a, b, progress, static (x, y, t) => x.WithValue(CombineNumber(x.Value, y.Value, t))));
    }

    internal static double CombineNumber(double from, double to, double? progress)
        => progress is { } t ? CssNumericInterpolation.Blend(from, to, t, 0, double.PositiveInfinity) : from + to;

    // ---- helpers -------------------------------------------------------------

    /// <summary>The components of a stored value: a list's items, or the value itself.</summary>
    public static IReadOnlyList<CssValue> Parts(CssValue? value) => value switch
    {
        null => [],
        CssValueList list => list.Values,
        _ => [value],
    };

    private static bool IsImage(CssValue value)
        => value is CssUrl or CssGradient
            || CssBackground.IsImageChoice(value)
            || (value is CssFunctionValue && CssBackground.ParseImages(value) is [not BackgroundImage.None]);

    private static bool IsSlash(CssValue value) => value is CssKeyword { Name: "/" };

    private static int NextSlashOrEnd(IReadOnlyList<CssValue> values, int start, out bool stoppedAtSlash)
    {
        for (var i = start; i < values.Count; i++)
        {
            if (IsSlash(values[i]))
            {
                stoppedAtSlash = true;
                return i;
            }

            if (values[i] is CssKeyword { Name: "stretch" or "repeat" or "round" or "space" or "none" } || IsImage(values[i]))
            {
                stoppedAtSlash = false;
                return i;
            }
        }

        stoppedAtSlash = false;
        return values.Count;
    }

    private static CssValue Group(IReadOnlyList<CssValue> values, int start, int end)
    {
        if (end - start == 1)
        {
            return values[start];
        }

        var group = new List<CssValue>(end - start);
        for (var i = start; i < end; i++)
        {
            group.Add(values[i]);
        }

        return new CssValueList(group);
    }

    private static bool IsNonNegativeLengthPercentage(CssValue value, bool allowPercentage, out LinearLengthPercentage length)
    {
        length = default;
        if (value is not (CssLength or CssPercentage or CssCalc) || (!allowPercentage && value is CssPercentage))
        {
            return false;
        }

        if (!CssBackground.TryLength(value, out length))
        {
            return false;
        }

        // The sign of a length-percentage sum can depend on the area.
        return (allowPercentage || length.Percent == 0)
            && ((allowPercentage && value is CssCalc) || (length.Px >= 0 && length.Percent >= 0));
    }

    private static BorderImageRepeatStyle? RepeatStyle(CssValue value) => value switch
    {
        CssKeyword { Name: "stretch" } => BorderImageRepeatStyle.Stretch,
        CssKeyword { Name: "repeat" } => BorderImageRepeatStyle.Repeat,
        CssKeyword { Name: "round" } => BorderImageRepeatStyle.Round,
        CssKeyword { Name: "space" } => BorderImageRepeatStyle.Space,
        _ => null,
    };

    private static string Keyword(BorderImageRepeatStyle style) => style switch
    {
        BorderImageRepeatStyle.Repeat => "repeat",
        BorderImageRepeatStyle.Round => "round",
        BorderImageRepeatStyle.Space => "space",
        _ => "stretch",
    };

    // CSS Box 4 §2: one to four values fill top, right, bottom, left.
    private static BorderImageSides<T> Expand<T>(ReadOnlySpan<T> values)
        where T : struct
        => values.Length switch
        {
            1 => BorderImageSides<T>.All(values[0]),
            2 => new(values[0], values[1], values[0], values[1]),
            3 => new(values[0], values[1], values[2], values[1]),
            _ => new(values[0], values[1], values[2], values[3]),
        };

    private static CssValue Shortest<T>(BorderImageSides<T> sides, Func<T, CssValue> toValue)
        where T : struct
    {
        var count = !sides.Left.Equals(sides.Right) ? 4
            : !sides.Bottom.Equals(sides.Top) ? 3
            : !sides.Right.Equals(sides.Top) ? 2
            : 1;
        if (count == 1)
        {
            return toValue(sides.Top);
        }

        var parts = new List<CssValue>(count) { toValue(sides.Top), toValue(sides.Right) };
        if (count > 2)
        {
            parts.Add(toValue(sides.Bottom));
        }

        if (count > 3)
        {
            parts.Add(toValue(sides.Left));
        }

        return new CssValueList(parts);
    }

    private static bool SameKinds<T>(BorderImageSides<T> a, BorderImageSides<T> b, Func<T, T, bool> same)
        where T : struct
        => same(a.Top, b.Top) && same(a.Right, b.Right) && same(a.Bottom, b.Bottom) && same(a.Left, b.Left);

    private static BorderImageSides<T> Map<T>(BorderImageSides<T> a, BorderImageSides<T> b, double? progress, Func<T, T, double?, T> map)
        where T : struct
        => new(map(a.Top, b.Top, progress), map(a.Right, b.Right, progress),
            map(a.Bottom, b.Bottom, progress), map(a.Left, b.Left, progress));

    private static string Text(CssValue value)
    {
        if (value is not CssValueList list)
        {
            return Item(value);
        }

        var builder = new StringBuilder();
        foreach (var item in list.Values)
        {
            if (builder.Length > 0)
            {
                builder.Append(' ');
            }

            builder.Append(Item(item));
        }

        return builder.ToString();

        static string Item(CssValue value) => value switch
        {
            CssNumber n => Number(n.Value),
            CssPercentage p => Number(p.Value) + "%",
            CssLength { Unit: CssLengthUnit.Px } l => Number(l.Value) + "px",
            CssCalc calc when CssBackground.TryLength(calc, out var length) => length.Serialize(),
            _ => Cascade.ComputedStyle.ToCssText(value),
        };
    }

    private static string Number(double value)
    {
        var rounded = Math.Round(value, 6);
        return rounded == 0 ? "0" : rounded.ToString("0.######", CultureInfo.InvariantCulture);
    }
}

/// <summary>The values of the five longhands one <c>border-image</c> shorthand sets, as authored.</summary>
public readonly record struct BorderImageShorthand(CssValue Source, CssValue Slice, CssValue Width, CssValue Outset, CssValue Repeat);
