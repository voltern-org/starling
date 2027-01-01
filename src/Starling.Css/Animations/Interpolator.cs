using System.Runtime.CompilerServices;
using Starling.Css.Properties;
using Starling.Css.PropertiesValues;
using Starling.Css.Transforms;
using Starling.Css.Values;
using static Starling.Css.Values.CssNumericInterpolation;

namespace Starling.Css.Animations;

/// <summary>
/// Per-property value interpolation. Easing can produce progress outside
/// [0, 1], so only exact endpoints bypass interpolation.
/// The interpolator dispatches on value type because the rules differ:
/// numbers and dimensions combine by component, colors interpolate in
/// premultiplied sRGB or Oklab, and transforms either lerp pairwise (matching function
/// signatures) or decompose to matrices and lerp those (mismatched lists,
/// per CSS Transforms 1 §10.2).
/// </summary>
public static partial class Interpolator
{
    /// <summary>The interpolated value of <paramref name="property"/>, a
    /// standard longhand or a custom property, at <paramref name="progress"/>.</summary>
    public static CssValue Interpolate(AnimatedProperty property, CssValue from, CssValue to, double progress)
        => property is AnimatedProperty.Standard standard
            ? Interpolate(standard.Id, from, to, progress)
            : InterpolateCustom(from, to, progress);

    /// <summary><see cref="Add(PropertyId, CssValue, CssValue)"/> for a standard longhand or a custom property.</summary>
    public static CssValue Add(AnimatedProperty property, CssValue underlying, CssValue value)
        => property is AnimatedProperty.Standard standard ? Add(standard.Id, underlying, value) : AddCustom(underlying, value, accumulate: false);

    /// <summary><see cref="Accumulate(PropertyId, CssValue, CssValue)"/> for a standard longhand or a custom property.</summary>
    public static CssValue Accumulate(AnimatedProperty property, CssValue underlying, CssValue value)
        => property is AnimatedProperty.Standard standard ? Accumulate(standard.Id, underlying, value) : AddCustom(underlying, value, accumulate: true);

    // CSS Properties and Values API 1 §2.6: a registered property
    // interpolates by its syntax; any other custom property, or a pair the
    // syntax cannot combine, is discrete.
    // At progress 0 and 1 the result is the endpoint itself, which keeps the
    // color of a transparent endpoint that premultiplied interpolation drops.
    private static CssValue InterpolateCustom(CssValue from, CssValue to, double progress)
    {
        if (from is not RegisteredPropertyValue a || to is not RegisteredPropertyValue b || !ReferenceEquals(a.Syntax, b.Syntax)
            || a.Syntax.Interpolate(a.Tokens, b.Tokens, progress) is not { } tokens)
        {
            return Discrete(from, to, progress);
        }

        return progress switch
        {
            0 => from,
            1 => to,
            _ => new RegisteredPropertyValue(tokens, a.Syntax),
        };
    }

    private static CssValue AddCustom(CssValue underlying, CssValue value, bool accumulate)
        => underlying is RegisteredPropertyValue a && value is RegisteredPropertyValue b && ReferenceEquals(a.Syntax, b.Syntax)
            && a.Syntax.Add(a.Tokens, b.Tokens, accumulate) is { } tokens
                ? new RegisteredPropertyValue(tokens, a.Syntax)
                : value;

    /// <summary>
    /// Returns the interpolated value of <paramref name="from"/> /
    /// <paramref name="to"/> at progress <paramref name="progress"/>. If
    /// the pair is not interpolable per the spec (mismatched value kinds,
    /// keyword endpoints other than identical), the function falls back to
    /// the discrete rule: return <paramref name="from"/> while
    /// <c>progress &lt; 0.5</c>, otherwise <paramref name="to"/>
    /// (CSS Transitions 1 §3.1).
    /// </summary>
    public static CssValue Interpolate(PropertyId property, CssValue from, CssValue to, double progress)
    {
        if (property == PropertyId.FontPalette)
        {
            return CssFontPalette.Interpolate(from, to, progress);
        }
        if (property is PropertyId.LetterSpacing or PropertyId.WordSpacing)
        {
            return CombineSpacing(from, to, progress) ?? Discrete(from, to, progress);
        }

        if (from is CssFunctionValue { Name: "stretch", Arguments: [var fromSize] }
            && to is CssFunctionValue { Name: "stretch", Arguments: [var toSize] } && IsSize(property)
            && CombineDimension(fromSize, toSize, progress, signed: false) is { } marginSize)
        {
            return new CssFunctionValue("stretch", [marginSize]);
        }

        if ((from is CssCalcSize || to is CssCalcSize) && IsSize(property))
        {
            return CombineSizes(from, to, progress) ?? Discrete(from, to, progress);
        }

        if (property is PropertyId.FontStretch or PropertyId.FontSizeAdjust or PropertyId.FontVariationSettings)
        {
            return CombineFontSettings(property, from, to, progress) ?? Discrete(from, to, progress);
        }

        if (IsBackgroundList(property))
        {
            return CombineBackground(property, from, to, progress) ?? Discrete(from, to, progress);
        }

        if (property is PropertyId.Filter or PropertyId.BackdropFilter)
        {
            return InterpolateFilters(from, to, progress) ?? Discrete(from, to, progress);
        }

        if (IsDimensionPair(property))
        {
            return CombineDimensions(from, to, progress, pair: true, signed: property == PropertyId.TextDecorationInset)
                ?? Discrete(from, to, progress);
        }

        if (IsBorderImageDimension(property))
        {
            return CombineBorderImage(property, from, to, progress) ?? Discrete(from, to, progress);
        }

        if (CssOpacity.AppliesTo(property))
        {
            from = CssOpacity.Number(from);
            to = CssOpacity.Number(to);
        }

        if (ReferenceEquals(from, to))
        {
            return from;
        }

        if (property is PropertyId.TextIndent or PropertyId.HyphenateLimitChars or PropertyId.HyphenateLimitLines)
        {
            return CombineText(property, from, to, progress) ?? Discrete(from, to, progress);
        }

        if (IsDimension(property) || (property == PropertyId.TabSize && from is CssLength && to is CssLength))
        {
            // At the length endpoint, calc(0% + length) retains the percentage basis.
            return CombineDimension(from, to, progress, SignedDimension(property)) ?? Discrete(from, to, progress);
        }

        if (from is CssColor initialColor && to is CssColor finalColor)
        {
            return InterpolateColor(initialColor, finalColor, progress);
        }

        if (property == PropertyId.BoxShadow)
        {
            return CombineBoxShadows(from, to, progress) ?? Discrete(from, to, progress);
        }
        if (property == PropertyId.TextShadow && from is CssTextShadow startShadow && to is CssTextShadow endShadow)
        {
            return CombineTextShadows(startShadow, endShadow, progress) ?? Discrete(from, to, progress);
        }

        if (property == PropertyId.Overlay)
        {
            return InterpolateOverlay(from, to, progress);
        }

        if (TryInterpolateIndividualProperty(property, from, to, progress, out var individual))
        {
            return individual;
        }

        if (property == PropertyId.Transform)
        {
            return TransformInterpolation.InterpolateTransform(from, to, progress) ?? Discrete(from, to, progress);
        }

        if (property == PropertyId.AspectRatio)
        {
            // CSS Values 4 §5.7.1: interpolate only matching, non-degenerate ratios.
            if (PropertyRegistry.ExpandRatio(from) is not CssValueList a || PropertyRegistry.ExpandRatio(to) is not CssValueList b
                || a.Values.Count != b.Values.Count
                || LogRatio(a.Values) is not { } fromLog || LogRatio(b.Values) is not { } toLog)
            {
                return Discrete(from, to, progress);
            }

            var numerator = new CssNumber(Math.Exp(Lerp(fromLog, toLog, progress)));
            return new CssValueList(a.Values.Count == 4
                ? [a.Values[0], numerator, a.Values[^2], new CssNumber(1)]
                : [numerator, a.Values[^2], new CssNumber(1)]);

            static double? LogRatio(IReadOnlyList<CssValue> parts)
                => parts is [.., CssNumber { Value: > 0 } x, CssKeyword { Name: "/" }, CssNumber { Value: > 0 } y]
                    && double.IsFinite(x.Value) && double.IsFinite(y.Value)
                    ? Math.Log(x.Value) - Math.Log(y.Value) : null;
        }

        // A mixed track keeps its percentage component even at the length endpoint.
        if (property is PropertyId.GridTemplateColumns or PropertyId.GridTemplateRows)
        {
            return InterpolateGridTracks(from, to, progress) ?? Discrete(from, to, progress);
        }

        if (progress == 0)
        {
            return from;
        }

        if (progress == 1)
        {
            return to;
        }

        if (property is PropertyId.Display or PropertyId.ContentVisibility)
        {
            // CSS Display §2.9 and CSS Contain §4.1 keep the box visible
            // throughout the open interval when entering or leaving.
            var hidden = property == PropertyId.Display ? "none" : "hidden";
            if (from is CssKeyword before && before.Name == hidden)
            {
                return progress > 0 ? to : from;
            }
            if (to is CssKeyword after && after.Name == hidden)
            {
                return progress < 1 ? from : to;
            }
        }

        if (property == PropertyId.BackgroundImage)
        {
            return InterpolateBackgroundImage(from, to, progress);
        }

        if (property == PropertyId.D && from is CssPathShape start && to is CssPathShape end)
        {
            return CssBasicShapeInterpolation.InterpolatePath(start, end, progress, interpolateFlags: true) ?? Discrete(from, to, progress);
        }

        if (property == PropertyId.ClipPath)
        {
            return from is CssClipPath a && to is CssClipPath b && CssClipPath.Interpolate(a, b, progress) is { } clip
                ? clip
                : Discrete(from, to, progress);
        }

        if (IsIntrinsicSize(property))
        {
            return CombineIntrinsicSize(from, to, progress) ?? Discrete(from, to, progress);
        }

        if (from.GetType() != to.GetType())
        {
            return Discrete(from, to, progress);
        }

        switch (from)
        {
            case CssNumber f when to is CssNumber t:
                return new CssNumber(InterpolateNumber(property, f.Value, t.Value, progress));

            case CssPercentage f when to is CssPercentage t:
                var percentage = Lerp(f.Value, t.Value, progress);
                return new CssPercentage(property == PropertyId.TextSizeAdjust ? Math.Max(0, percentage) : percentage);

            case CssLength f when to is CssLength t:
                // Same-unit fast path keeps the result in the source unit so
                // subsequent computed-value passes don't need a second
                // conversion. Different units fall through to the px
                // common-denominator branch handled below.
                if (f.Unit == t.Unit)
                {
                    return new CssLength(Lerp(f.Value, t.Value, progress), f.Unit);
                }

                if (TryToPx(f, out var fpx) && TryToPx(t, out var tpx))
                {
                    return new CssLength(Lerp(fpx, tpx, progress), CssLengthUnit.Px);
                }

                return Discrete(from, to, progress);

            case CssTime f when to is CssTime t:
                return new CssTime(Lerp(f.InSeconds, t.InSeconds, progress), CssTimeUnit.Seconds);

            case CssAngle f when to is CssAngle t:
                // Interpolate in degrees so different angle units (turn, rad)
                // can mix; convert the result back into degrees as a stable
                // canonical unit.
                return new CssAngle(Lerp(f.InDegrees, t.InDegrees, progress), CssAngleUnit.Degrees);

        }

        return Discrete(from, to, progress);
    }

    /// <summary>
    /// Combines <paramref name="value"/> with <paramref name="underlying"/> for
    /// the <c>add</c> composite operation (CSS Values 4 §5.2 "value addition").
    /// Numbers, percentages, absolute lengths, angles and colors add per
    /// component. Transform lists concatenate. Ratios keep the underlying value.
    /// </summary>
    public static CssValue Add(PropertyId property, CssValue underlying, CssValue value)
    {
        var combined = property switch
        {
            PropertyId.Transform => TransformInterpolation.AddTransform(underlying, value),
            PropertyId.TextIndent or PropertyId.HyphenateLimitChars or PropertyId.HyphenateLimitLines =>
                CombineText(property, underlying, value, null),
            PropertyId.AspectRatio => underlying,
            _ when CssOpacity.AppliesTo(property) => Sum(CssOpacity.Number(underlying), CssOpacity.Number(value)),
            PropertyId.BoxShadow => AddBoxShadows(underlying, value),
            _ when IsDimensionPair(property) => CombineDimensions(underlying, value, null, pair: true, signed: property == PropertyId.TextDecorationInset),
            _ when IsBorderImageDimension(property) => CombineBorderImage(property, underlying, value, null),
            _ when IsBackgroundList(property) => CombineBackground(property, underlying, value, null),
            PropertyId.FontStretch or PropertyId.FontSizeAdjust or PropertyId.FontVariationSettings =>
                CombineFontSettings(property, underlying, value, null),
            PropertyId.TextShadow when underlying is CssTextShadow a && value is CssTextShadow b =>
                new CssTextShadow([.. a.Layers, .. b.Layers]),
            PropertyId.GridTemplateColumns or PropertyId.GridTemplateRows => InterpolateGridTracks(underlying, value, null),
            PropertyId.LetterSpacing or PropertyId.WordSpacing => CombineSpacing(underlying, value, null),
            _ when IsIntrinsicSize(property) => CombineIntrinsicSize(underlying, value, null),
            PropertyId.Translate => AddTranslateValue(underlying, value),
            PropertyId.Scale => TransformInterpolation.CombineScale(underlying, value, accumulate: false),
            PropertyId.Rotate => TransformInterpolation.AddRotate(underlying, value),
            PropertyId.TransformOrigin or PropertyId.PerspectiveOrigin => AddOriginValue(property, underlying, value),
            _ when IsSize(property) && (underlying is CssCalcSize || value is CssCalcSize) => CombineSizes(underlying, value, null),
            _ when IsDimension(property) => CombineDimension(underlying, value, null, SignedDimension(property)),
            _ => Sum(underlying, value),
        };
        return combined ?? value;
    }

    /// <summary>
    /// Combines <paramref name="value"/> with <paramref name="underlying"/> for
    /// the <c>accumulate</c> composite operation (CSS Values 4 §5.3). Transform
    /// lists with matching functions add each argument and scales add their
    /// excess over 1. Other values add as <see cref="Add(PropertyId, CssValue, CssValue)"/> does.
    /// </summary>
    public static CssValue Accumulate(PropertyId property, CssValue underlying, CssValue value)
    {
        var combined = property switch
        {
            PropertyId.Transform => TransformInterpolation.AccumulateTransform(underlying, value),
            PropertyId.TextIndent or PropertyId.HyphenateLimitChars or PropertyId.HyphenateLimitLines =>
                CombineText(property, underlying, value, null),
            PropertyId.AspectRatio => underlying,
            _ when CssOpacity.AppliesTo(property) => Sum(CssOpacity.Number(underlying), CssOpacity.Number(value)),
            PropertyId.BoxShadow => CombineBoxShadows(underlying, value, null),
            _ when IsDimensionPair(property) => CombineDimensions(underlying, value, null, pair: true, signed: property == PropertyId.TextDecorationInset),
            _ when IsBorderImageDimension(property) => CombineBorderImage(property, underlying, value, null),
            _ when IsBackgroundList(property) => CombineBackground(property, underlying, value, null),
            PropertyId.FontStretch or PropertyId.FontSizeAdjust or PropertyId.FontVariationSettings =>
                CombineFontSettings(property, underlying, value, null),
            PropertyId.TextShadow when underlying is CssTextShadow a && value is CssTextShadow b =>
                CombineTextShadows(a, b, null),
            PropertyId.GridTemplateColumns or PropertyId.GridTemplateRows => InterpolateGridTracks(underlying, value, null),
            PropertyId.LetterSpacing or PropertyId.WordSpacing => CombineSpacing(underlying, value, null),
            _ when IsIntrinsicSize(property) => CombineIntrinsicSize(underlying, value, null),
            PropertyId.Translate => AddTranslateValue(underlying, value),
            PropertyId.Scale => TransformInterpolation.CombineScale(underlying, value, accumulate: true),
            PropertyId.Rotate => TransformInterpolation.AddRotate(underlying, value),
            PropertyId.TransformOrigin or PropertyId.PerspectiveOrigin => AddOriginValue(property, underlying, value),
            _ when IsSize(property) && (underlying is CssCalcSize || value is CssCalcSize) => CombineSizes(underlying, value, null),
            _ when IsDimension(property) => CombineDimension(underlying, value, null, SignedDimension(property)),
            _ => Sum(underlying, value),
        };
        return combined ?? value;
    }

    private static bool IsDimensionPair(PropertyId property) => property is PropertyId.BorderSpacing or PropertyId.TextDecorationInset
        or PropertyId.BorderTopLeftRadius or PropertyId.BorderTopRightRadius
        or PropertyId.BorderBottomRightRadius or PropertyId.BorderBottomLeftRadius;

    private static bool IsBorderImageDimension(PropertyId property)
        => property is PropertyId.BorderImageSlice or PropertyId.BorderImageWidth or PropertyId.BorderImageOutset;

    private static CssValue? CombineBorderImage(PropertyId property, CssValue from, CssValue to, double? progress)
        => property switch
        {
            PropertyId.BorderImageSlice => CssBorderImage.CombineSlice(from, to, progress),
            PropertyId.BorderImageWidth => CssBorderImage.CombineWidth(from, to, progress),
            PropertyId.BorderImageOutset => CssBorderImage.CombineOutset(from, to, progress),
            _ => null,
        };

    private static CssValue InterpolateDimensions(CssValue from, CssValue to, double progress, bool pair)
        => CombineDimensions(from, to, progress, pair) ?? Discrete(from, to, progress);

    // A single radius or spacing supplies both axes before addition or interpolation.
    private static CssValue? CombineDimensions(CssValue from, CssValue to, double? progress, bool pair, bool signed = false)
    {
        var (fromX, fromY) = Axes(from);
        var (toX, toY) = Axes(to);
        var x = CombineDimension(fromX, toX, progress, signed);
        if (x is null || !pair || (ReferenceEquals(fromX, fromY) && ReferenceEquals(toX, toY)))
        {
            return x;
        }

        var y = CombineDimension(fromY, toY, progress, signed);
        return y is null ? null : x == y ? x : new CssValueList([x, y]);

        static (CssValue, CssValue) Axes(CssValue value) =>
            value is CssValueList { Values: [var horizontal, var vertical] } ? (horizontal, vertical) : (value, value);
    }

    /// <summary>The per-channel sum of two colors, clamped (CSS Values 4 §5.2).</summary>
    internal static CssColor AddColors(CssColor x, CssColor y) => new(
        (byte)Math.Min(255, x.R + y.R),
        (byte)Math.Min(255, x.G + y.G),
        (byte)Math.Min(255, x.B + y.B),
        (byte)Math.Min(255, x.A + y.A));

    private static CssValue? Sum(CssValue a, CssValue b) => (a, b) switch
    {
        (CssNumber x, CssNumber y) => new CssNumber(x.Value + y.Value),
        (CssPercentage x, CssPercentage y) => new CssPercentage(x.Value + y.Value),
        (CssLength x, CssLength y) when x.Unit == y.Unit => new CssLength(x.Value + y.Value, x.Unit),
        (CssLength x, CssLength y) when TryToPx(x, out var xp) && TryToPx(y, out var yp) => new CssLength(xp + yp, CssLengthUnit.Px),
        (CssAngle x, CssAngle y) => new CssAngle(x.InDegrees + y.InDegrees, CssAngleUnit.Degrees),
        (CssColor x, CssColor y) => AddColors(x, y),
        _ => null,
    };

    /// <summary>
    /// Returns true when <paramref name="property"/> is animatable per the
    /// CSS property registry. The shortlist mirrors the properties we
    /// currently interpolate; anything else falls back to discrete switch.
    /// </summary>
    public static bool IsAnimatable(PropertyId property) => property switch
    {
        PropertyId.FlexGrow or PropertyId.FlexShrink or PropertyId.Order or PropertyId.ZIndex => true,
        PropertyId.ColumnCount or PropertyId.Orphans or PropertyId.Widows => true,
        PropertyId.TextIndent or PropertyId.HyphenateLimitChars or PropertyId.HyphenateLimitLines => true,
        PropertyId.FontWeight or PropertyId.TabSize or PropertyId.ShapeImageThreshold or PropertyId.TextSizeAdjust => true,
        PropertyId.FontStretch or PropertyId.FontSizeAdjust or PropertyId.FontVariationSettings or PropertyId.FontPalette => true,
        PropertyId.Opacity or PropertyId.AspectRatio => true,
        PropertyId.GridTemplateColumns or PropertyId.GridTemplateRows => true,
        _ when IsIntrinsicSize(property) => true,
        PropertyId.Color => true,
        PropertyId.BackgroundColor => true,
        PropertyId.BorderTopColor or PropertyId.BorderRightColor
            or PropertyId.BorderBottomColor or PropertyId.BorderLeftColor => true,
        _ when IsDimension(property) => true,
        _ when IsDimensionPair(property) => true,
        PropertyId.OutlineColor or PropertyId.AccentColor or PropertyId.CaretColor
            or PropertyId.ColumnRuleColor or PropertyId.TextDecorationColor or PropertyId.TextEmphasisColor => true,
        PropertyId.LineHeight or PropertyId.LetterSpacing or PropertyId.WordSpacing => true,
        PropertyId.Transform or PropertyId.Translate or PropertyId.Scale or PropertyId.Rotate => true,
        PropertyId.Perspective or PropertyId.TransformOrigin or PropertyId.PerspectiveOrigin => true,
        PropertyId.BoxShadow or PropertyId.TextShadow or PropertyId.Filter or PropertyId.BackdropFilter => true,
        PropertyId.BackgroundImage => true,
        _ when IsBackgroundList(property) => true,
        PropertyId.ClipPath or PropertyId.D => true,
        _ when IsBorderImageDimension(property) => true,
        PropertyId.Fill or PropertyId.Stroke or PropertyId.StopColor or PropertyId.FloodColor => true,
        PropertyId.X or PropertyId.Y or PropertyId.Cx or PropertyId.Cy or PropertyId.R or PropertyId.Rx or PropertyId.Ry => true,
        PropertyId.StrokeWidth or PropertyId.StrokeDashoffset or PropertyId.StrokeMiterlimit => true,
        PropertyId.FillOpacity or PropertyId.StrokeOpacity or PropertyId.StopOpacity or PropertyId.FloodOpacity => true,
        _ => false,
    };

    /// <summary>Every property <see cref="IsAnimatable"/> accepts: the set <c>transition-property: all</c> covers.</summary>
    public static IReadOnlyList<PropertyId> AnimatableProperties { get; } =
        Array.FindAll(Enum.GetValues<PropertyId>(), IsAnimatable);

    /// <summary>
    /// True when <see cref="Interpolate(PropertyId, CssValue, CssValue, double)"/> blends <paramref name="from"/> into <paramref name="to"/>.
    /// False when the pair only switches discretely, such as <c>auto</c> to a length, and for equal references.
    /// </summary>
    public static bool CanInterpolate(PropertyId property, CssValue from, CssValue to)
        // Compatible lists can switch individual tracks discretely, even with only one track.
        => property is PropertyId.GridTemplateColumns or PropertyId.GridTemplateRows
            ? !ReferenceEquals(from, to) && InterpolateGridTracks(from, to, 0.25) is not null
            : IsAnimatable(property) && !ReferenceEquals(Interpolate(property, from, to, 0.25), from);

    /// <summary><see cref="CanInterpolate(PropertyId, CssValue, CssValue)"/> for a standard longhand or a custom property.</summary>
    public static bool CanInterpolate(AnimatedProperty property, CssValue from, CssValue to)
        => property is AnimatedProperty.Standard standard
            ? CanInterpolate(standard.Id, from, to)
            : !ReferenceEquals(Interpolate(property, from, to, 0.25), from);

    private static double Lerp(double a, double b, double t) => a + (b - a) * t;

    private static double InterpolateNumber(PropertyId property, double from, double to, double progress)
        => property switch
        {
            PropertyId.Order or PropertyId.ZIndex => Blend(from, to, progress, int.MinValue, int.MaxValue, integer: true),
            PropertyId.ColumnCount or PropertyId.Orphans or PropertyId.Widows => Blend(from, to, progress, 1, int.MaxValue, integer: true),
            PropertyId.FlexGrow or PropertyId.FlexShrink or PropertyId.TabSize or PropertyId.LineHeight
                or PropertyId.StrokeWidth => Blend(from, to, progress, 0, double.PositiveInfinity),
            PropertyId.StrokeMiterlimit => Blend(from, to, progress, 1, double.PositiveInfinity),
            _ when CssOpacity.AppliesTo(property) => Blend(from, to, progress, 0, 1),
            PropertyId.FontWeight => Blend(from, to, progress, 1, 1000),
            _ => Lerp(from, to, progress),
        };

    private static CssValue Discrete(CssValue from, CssValue to, double progress)
        => progress < 0.5 ? from : to;

    // CSS Position 4 §3.4: with an auto endpoint, progress in (0, 1) stays
    // auto and other progress values take the closer endpoint.
    private static CssValue InterpolateOverlay(CssValue from, CssValue to, double progress)
    {
        if (from is not CssKeyword { Name: "auto" } && to is not CssKeyword { Name: "auto" })
        {
            return Discrete(from, to, progress);
        }

        if (progress <= 0)
        {
            return from;
        }

        if (progress >= 1)
        {
            return to;
        }

        return new CssKeyword("auto");
    }

    // ---- background-image gradients (CSS Images 3 §3.4.1) ------------------

    /// <summary>Typed view of a background-image endpoint: one entry per
    /// layer, null when the layer is not a gradient (url(), none, image-set).</summary>
    private sealed class ParsedImageLayers
    {
        public ParsedImageLayers(CssGradient?[] layers) => Layers = layers;

        public readonly CssGradient?[] Layers;
    }

    private static readonly ConditionalWeakTable<CssValue, ParsedImageLayers> ImageLayersCache = new();

    private static CssValue InterpolateBackgroundImage(CssValue from, CssValue to, double p)
    {
        // Fast path: both endpoints already typed (single-gradient transitions
        // land here every sampled frame) — lerp directly, no per-sample
        // wrapper allocation.
        if (from is CssGradient fg && to is CssGradient tg)
        {
            return TryLerpGradient(fg, tg, p, out var direct) ? direct! : Discrete(from, to, p);
        }

        var a = ImageLayersCache.GetValue(from, static v => ParseImageLayers(v));
        var b = ImageLayersCache.GetValue(to, static v => ParseImageLayers(v));

        var n = a.Layers.Length;
        if (n == 0 || n != b.Layers.Length)
        {
            return Discrete(from, to, p);
        }

        // Single layer stays a bare CssGradient; multi-layer becomes a clean
        // CssValueList of gradients (the same shape the `background` shorthand
        // produces, which the paint layer iterates per layer).
        if (n == 1)
        {
            var ga = a.Layers[0];
            var gb = b.Layers[0];
            if (ga is null || gb is null || !TryLerpGradient(ga, gb, p, out var lerped))
            {
                return Discrete(from, to, p);
            }

            return lerped!;
        }

        var values = new CssValue[n];
        for (var i = 0; i < n; i++)
        {
            var ga = a.Layers[i];
            var gb = b.Layers[i];
            if (ga is null || gb is null || !TryLerpGradient(ga, gb, p, out var lerped))
            {
                return Discrete(from, to, p);
            }

            values[i] = lerped!;
        }
        return new CssValueList(values);
    }

    private static ParsedImageLayers ParseImageLayers(CssValue value)
    {
        if (value is CssGradient g)
        {
            return new ParsedImageLayers([g]);
        }

        if (value is CssValueList list)
        {
            var layers = new List<CssGradient?>(list.Values.Count);
            foreach (var item in list.Values)
            {
                // Longhand lists keep top-level commas as empty/"," keywords
                // (see CssBoxShadowParser.IsCommaSeparator); shorthand-built
                // lists carry one value per layer with no separators.
                if (item is CssKeyword { Name: "" or "," })
                {
                    continue;
                }

                layers.Add(ParseImageLayer(item));
            }
            return new ParsedImageLayers(layers.ToArray());
        }
        return new ParsedImageLayers([ParseImageLayer(value)]);
    }

    private static CssGradient? ParseImageLayer(CssValue value)
        => value switch
        {
            CssGradient g => g,
            CssFunctionValue fn when CssGradientParser.TryParseFunction(fn, out var g) => g,
            _ => null,
        };

    private static bool TryLerpGradient(CssGradient a, CssGradient b, double p, out CssGradient? result)
    {
        result = null;
        // Interpolable only between the same gradient shape: same kind, same
        // repeating flag, same stop count (CSS Images 3 §3.4.1). Radial
        // keyword shape/size and the color-interpolation prelude must match —
        // none of those lerp without layout context.
        if (a.Kind != b.Kind || a.Repeating != b.Repeating)
        {
            return false;
        }

        if (a.Stops.Count != b.Stops.Count)
        {
            return false;
        }

        if (!TryLerpRadialShape(a.Shape, b.Shape, p, out var shape))
        {
            return false;
        }

        if (!Equals(a.Interpolation, b.Interpolation))
        {
            return false;
        }

        if (!TryLerpGradientLine(a, b, p, out var line))
        {
            return false;
        }

        // `at <position>` center (radial/conic): null means center, so both
        // endpoints always resolve; keep null when both ends used the default.
        BackgroundPosition? position = a.Position is null && b.Position is null
            ? null
            : new BackgroundPosition(
                LerpPositionAxis((a.Position ?? Center).X, (b.Position ?? Center).X, p),
                LerpPositionAxis((a.Position ?? Center).Y, (b.Position ?? Center).Y, p));

        var stops = new CssColorStop[a.Stops.Count];
        for (var i = 0; i < stops.Length; i++)
        {
            var sa = a.Stops[i];
            var sb = b.Stops[i];
            if (sa.IsHint != sb.IsHint)
            {
                return false; // hint must pair with hint
            }

            CssGradientStopPosition? pos;
            if (sa.Position is null && sb.Position is null)
            {
                pos = null; // both auto-distributed — stays auto
            }
            else if (sa.Position is { } qa && sb.Position is { } qb)
            {
                pos = new CssGradientStopPosition(LerpLengthPercentage(qa.Offset, qb.Offset, p));
            }
            else
            {
                // An auto position needs the gradient line length to resolve.
                return false;
            }

            // A hint's color is a sentinel (transparent black) — carry it
            // through unchanged instead of lerping the sentinel.
            var color = sa.IsHint ? sa.Color : InterpolateColor(sa.Color, sb.Color, p);
            stops[i] = new CssColorStop(color, pos, sa.IsHint);
        }

        result = new CssGradient(a.Kind, a.Repeating, stops, line, position, a.Interpolation) { Shape = shape };
        return true;
    }

    private static readonly BackgroundPosition Center = new(BackgroundPositionAxis.Center, BackgroundPositionAxis.Center);

    // Both offsets measured from the start edge, so `right 10px` and `20%`
    // interpolate as `calc(100% - 10px)` and `20%`.
    private static BackgroundPositionAxis LerpPositionAxis(BackgroundPositionAxis a, BackgroundPositionAxis b, double p)
    {
        var from = a.Edge == BackgroundEdge.Start ? a.Offset : a.Offset.FromOppositeEdge();
        var to = b.Edge == BackgroundEdge.Start ? b.Offset : b.Offset.FromOppositeEdge();
        return new BackgroundPositionAxis(BackgroundEdge.Start, LerpLengthPercentage(from, to, p))
        {
            Calculation = a.Calculation is not null || b.Calculation is not null ? CombinePositionCalculation(a, b, p) : null,
        };
    }

    private static LinearLengthPercentage LerpLengthPercentage(LinearLengthPercentage a, LinearLengthPercentage b, double p)
        => LinearLengthPercentage.Sum(Lerp(a.Px, b.Px, p), Lerp(a.Percent, b.Percent, p));

    // An extent keyword interpolates only with itself; explicit radii of the
    // same shape interpolate per radius.
    private static bool TryLerpRadialShape(CssRadialShape a, CssRadialShape b, double p, out CssRadialShape shape)
    {
        switch (a, b)
        {
            case (CssRadialShape.Circle ca, CssRadialShape.Circle cb):
                shape = new CssRadialShape.Circle(Lerp(ca.Radius, cb.Radius, p));
                return true;
            case (CssRadialShape.Ellipse ea, CssRadialShape.Ellipse eb):
                shape = new CssRadialShape.Ellipse(
                    LerpLengthPercentage(ea.RadiusX, eb.RadiusX, p),
                    LerpLengthPercentage(ea.RadiusY, eb.RadiusY, p));
                return true;
            default:
                shape = a;
                return a == b;
        }
    }

    private static bool TryLerpGradientLine(CssGradient a, CssGradient b, double p, out CssGradientLine? line)
    {
        line = null;
        var la = a.Line;
        var lb = b.Line;
        if (Equals(la, lb))
        {
            line = la; // identical (or both default) — keep as-is
            return true;
        }

        // Differing lines interpolate only when both resolve to pure angles.
        // `to <side-or-corner>` needs the box aspect ratio to become an angle,
        // so any mismatch involving sides stays discrete.
        var defaultDeg = a.Kind == CssGradientKind.Linear ? 180.0 : 0.0; // linear default `to bottom`; conic default 0deg
        if (!TryLineAngle(la, defaultDeg, out var da) || !TryLineAngle(lb, defaultDeg, out var db))
        {
            return false;
        }

        line = CssGradientLine.FromAngle(Lerp(da, db, p));
        return true;
    }

    private static bool TryLineAngle(CssGradientLine? l, double defaultDeg, out double degrees)
    {
        if (l is null)
        {
            degrees = defaultDeg;
            return true;
        }
        if (l.AngleDegrees is { } d)
        {
            degrees = d;
            return true;
        }
        degrees = 0;
        return false;
    }

    private static bool TryToPx(CssLength l, out double px)
    {
        // Absolute units only. Anything font-relative or viewport-relative
        // needs the resolution context to land in px; without it the
        // interpolator surrenders and the caller switches to discrete.
        switch (l.Unit)
        {
            case CssLengthUnit.Px: px = l.Value; return true;
            case CssLengthUnit.Pt: px = l.Value * 4.0 / 3.0; return true;
            case CssLengthUnit.Pc: px = l.Value * 16.0; return true;
            case CssLengthUnit.In: px = l.Value * 96.0; return true;
            case CssLengthUnit.Cm: px = l.Value * 96.0 / 2.54; return true;
            case CssLengthUnit.Mm: px = l.Value * 96.0 / 25.4; return true;
            case CssLengthUnit.Q: px = l.Value * 96.0 / 25.4 / 4.0; return true;
            default: px = 0; return false;
        }
    }
}
