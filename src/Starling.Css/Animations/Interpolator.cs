using System.Runtime.CompilerServices;
using Starling.Css.Properties;
using Starling.Css.PropertiesValues;
using Starling.Css.Transforms;
using Starling.Css.Values;

namespace Starling.Css.Animations;

/// <summary>
/// Per-property value interpolation. Easing can produce progress outside
/// [0, 1], so only exact endpoints bypass interpolation.
/// The interpolator dispatches on value type because the rules differ:
/// numeric and length values lerp directly, colors lerp in sRGB component
/// space, and transform lists either lerp pairwise (matching function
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
        if ((from is CssCalcSize || to is CssCalcSize) && IsSize(property))
        {
            return CombineSizes(from, to, progress) ?? Discrete(from, to, progress);
        }

        if (property is PropertyId.Filter or PropertyId.BackdropFilter)
        {
            return InterpolateFilters(from, to, progress) ?? Discrete(from, to, progress);
        }

        if (property is PropertyId.MaxHeight or PropertyId.BorderTopLeftRadius or PropertyId.BorderTopRightRadius
            or PropertyId.BorderBottomRightRadius or PropertyId.BorderBottomLeftRadius)
        {
            return InterpolateDimensions(from, to, progress, pair: property != PropertyId.MaxHeight);
        }

        if (progress == 0)
        {
            return from;
        }

        if (progress == 1)
        {
            return to;
        }

        if (ReferenceEquals(from, to))
        {
            return from;
        }

        if (InterpolateTransformProperty(property, from, to, progress, out var transformed))
        {
            return transformed;
        }

        // Shadow lists and gradient images are stored in the cascade as raw
        // value trees (CssValueList / CssFunctionValue), so the type switch
        // below would never pair them up. Dispatch on the property id and
        // parse to the typed form once per endpoint (cached — the transition
        // engines hold stable endpoint references and sample per frame).
        if (property == PropertyId.BoxShadow)
        {
            return InterpolateBoxShadowValue(from, to, progress);
        }

        if (property == PropertyId.TextShadow && from is CssTextShadow fromText && to is CssTextShadow toText)
        {
            return InterpolateTextShadow(fromText, toText, progress);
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

        // CSS Backgrounds 3 §6.3, §6.4: slice, width and outset interpolate
        // per side when both sides hold the same kind of value.
        var borderImage = property switch
        {
            PropertyId.BorderImageSlice => CssBorderImage.InterpolateSlice(from, to, progress),
            PropertyId.BorderImageWidth => CssBorderImage.InterpolateWidth(from, to, progress),
            PropertyId.BorderImageOutset => CssBorderImage.InterpolateOutset(from, to, progress),
            _ => null,
        };
        if (borderImage is not null)
        {
            return borderImage;
        }

        if (property is PropertyId.BorderImageSlice or PropertyId.BorderImageWidth or PropertyId.BorderImageOutset)
        {
            return Discrete(from, to, progress);
        }

        if (from.GetType() != to.GetType())
        {
            return Discrete(from, to, progress);
        }

        switch (from)
        {
            case CssNumber f when to is CssNumber t:
                return new CssNumber(Lerp(f.Value, t.Value, progress));

            case CssPercentage f when to is CssPercentage t:
                return new CssPercentage(Lerp(f.Value, t.Value, progress));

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

            case CssColor f when to is CssColor t:
                return InterpolateColor(f, t, progress);

        }

        return Discrete(from, to, progress);
    }

    /// <summary>
    /// Combines <paramref name="value"/> with <paramref name="underlying"/> for
    /// the <c>add</c> composite operation (CSS Values 4 §5.2 "value addition").
    /// Numbers, percentages, absolute lengths, angles and colors add per
    /// component. Transform lists concatenate. A pair that has no addition
    /// returns <paramref name="value"/>, as the <c>replace</c> operation would.
    /// </summary>
    public static CssValue Add(PropertyId property, CssValue underlying, CssValue value)
    {
        var combined = property switch
        {
            PropertyId.Transform => TransformInterpolation.AddTransform(underlying, value),
            PropertyId.Translate => TransformInterpolation.AddTranslate(underlying, value),
            PropertyId.Scale => TransformInterpolation.CombineScale(underlying, value, accumulate: false),
            PropertyId.Rotate => TransformInterpolation.AddRotate(underlying, value),
            _ when IsSize(property) && (underlying is CssCalcSize || value is CssCalcSize) => CombineSizes(underlying, value, null),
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
            PropertyId.Translate => TransformInterpolation.AddTranslate(underlying, value),
            PropertyId.Scale => TransformInterpolation.CombineScale(underlying, value, accumulate: true),
            PropertyId.Rotate => TransformInterpolation.AddRotate(underlying, value),
            _ when IsSize(property) && (underlying is CssCalcSize || value is CssCalcSize) => CombineSizes(underlying, value, null),
            _ => Sum(underlying, value),
        };
        return combined ?? value;
    }

    private static bool InterpolateTransformProperty(PropertyId property, CssValue from, CssValue to, double progress, out CssValue result)
    {
        var blended = property switch
        {
            PropertyId.Transform => TransformInterpolation.InterpolateTransform(from, to, progress),
            PropertyId.Translate => TransformInterpolation.InterpolateTranslate(from, to, progress),
            PropertyId.Scale => TransformInterpolation.InterpolateScale(from, to, progress),
            PropertyId.Rotate => TransformInterpolation.InterpolateRotate(from, to, progress),
            _ => null,
        };
        if (property is PropertyId.Transform or PropertyId.Translate or PropertyId.Scale or PropertyId.Rotate)
        {
            result = blended ?? Discrete(from, to, progress);
            return true;
        }

        result = from;
        return false;
    }

    // CSS Sizing 3 and CSS Backgrounds 3: these non-negative dimensions
    // interpolate as length-percentages, including overshooting easing curves.
    private static CssValue InterpolateDimensions(CssValue from, CssValue to, double progress, bool pair)
    {
        if (progress == 0 || ReferenceEquals(from, to))
        {
            return from;
        }
        if (progress == 1)
        {
            return to;
        }

        var (fromX, fromY) = Axes(from);
        var (toX, toY) = Axes(to);
        var x = Blend(fromX, toX, progress);
        if (x is null)
        {
            return Discrete(from, to, progress);
        }
        if (!pair || (ReferenceEquals(fromX, fromY) && ReferenceEquals(toX, toY)))
        {
            return x;
        }

        var y = Blend(fromY, toY, progress);
        return y is null ? Discrete(from, to, progress) : x == y ? x : new CssValueList([x, y]);

        static (CssValue, CssValue) Axes(CssValue value) =>
            value is CssValueList { Values: [var horizontal, var vertical] } ? (horizontal, vertical) : (value, value);

        static CssValue? Blend(CssValue from, CssValue to, double progress)
        {
            if (!CssBasicShapeParser.TryParseLengthPercentage(from, out var a)
                || !CssBasicShapeParser.TryParseLengthPercentage(to, out var b))
            {
                return null;
            }

            var sample = CssBasicShapeInterpolation.Lerp(a, b, progress);
            if (sample.Length is { } length)
            {
                return length.Value < 0 ? CssLength.Zero : length;
            }
            return sample.IsPercentage ? new CssPercentage(Math.Max(0, sample.Percentage)) : sample.Calc;
        }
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
        PropertyId.Opacity => true,
        PropertyId.Color => true,
        PropertyId.BackgroundColor => true,
        PropertyId.BorderTopColor or PropertyId.BorderRightColor
            or PropertyId.BorderBottomColor or PropertyId.BorderLeftColor => true,
        PropertyId.Width or PropertyId.Height or PropertyId.MaxHeight or PropertyId.MinHeight
            or PropertyId.MaxWidth or PropertyId.MinWidth or PropertyId.FlexBasis => true,
        PropertyId.BorderTopLeftRadius or PropertyId.BorderTopRightRadius
            or PropertyId.BorderBottomRightRadius or PropertyId.BorderBottomLeftRadius => true,
        PropertyId.Top or PropertyId.Right or PropertyId.Bottom or PropertyId.Left => true,
        PropertyId.MarginTop or PropertyId.MarginRight or PropertyId.MarginBottom or PropertyId.MarginLeft => true,
        PropertyId.PaddingTop or PropertyId.PaddingRight or PropertyId.PaddingBottom or PropertyId.PaddingLeft => true,
        PropertyId.BorderTopWidth or PropertyId.BorderRightWidth
            or PropertyId.BorderBottomWidth or PropertyId.BorderLeftWidth => true,
        PropertyId.FontSize or PropertyId.LineHeight or PropertyId.LetterSpacing or PropertyId.WordSpacing => true,
        PropertyId.Transform or PropertyId.Translate or PropertyId.Scale or PropertyId.Rotate => true,
        PropertyId.Perspective => true,
        PropertyId.BoxShadow or PropertyId.TextShadow or PropertyId.Filter or PropertyId.BackdropFilter => true,
        PropertyId.BackgroundImage => true,
        PropertyId.ClipPath or PropertyId.D => true,
        PropertyId.BorderImageSlice or PropertyId.BorderImageWidth or PropertyId.BorderImageOutset => true,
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
        // The discrete fallback returns `from` itself before the midpoint; a blend allocates a new value.
        => IsAnimatable(property) && !ReferenceEquals(Interpolate(property, from, to, 0.25), from);

    /// <summary><see cref="CanInterpolate(PropertyId, CssValue, CssValue)"/> for a standard longhand or a custom property.</summary>
    public static bool CanInterpolate(AnimatedProperty property, CssValue from, CssValue to)
        => property is AnimatedProperty.Standard standard
            ? CanInterpolate(standard.Id, from, to)
            : !ReferenceEquals(Interpolate(property, from, to, 0.25), from);

    private static double Lerp(double a, double b, double t) => a + (b - a) * t;

    private static CssValue Discrete(CssValue from, CssValue to, double progress)
        => progress < 0.5 ? from : to;

    internal static CssColor InterpolateColor(CssColor a, CssColor b, double p)
    {
        // Spec (CSS Color 4 §12): interpolation happens in the colour space
        // specified by `color-interpolation-method`, defaulting to sRGB.
        // Component lerp on premultiplied alpha avoids the bleed-through
        // artefact when fading to transparent.
        var aa = a.A / 255.0;
        var ba = b.A / 255.0;
        var ar = a.R * aa;
        var ag = a.G * aa;
        var ab = a.B * aa;
        var br = b.R * ba;
        var bg = b.G * ba;
        var bb = b.B * ba;
        var oa = Lerp(aa, ba, p);
        var or = Lerp(ar, br, p);
        var og = Lerp(ag, bg, p);
        var ob = Lerp(ab, bb, p);
        var outA = (byte)Math.Clamp(Math.Round(oa * 255), 0, 255);
        var outR = oa < 1e-6 ? (byte)0 : (byte)Math.Clamp(Math.Round(or / oa), 0, 255);
        var outG = oa < 1e-6 ? (byte)0 : (byte)Math.Clamp(Math.Round(og / oa), 0, 255);
        var outB = oa < 1e-6 ? (byte)0 : (byte)Math.Clamp(Math.Round(ob / oa), 0, 255);
        return new CssColor(outR, outG, outB, outA);
    }

    // ---- box-shadow / text-shadow (CSS Backgrounds 3 §6) -------------------

    // Parse-once cache for raw box-shadow endpoints. Transition/animation
    // endpoints are stable object references for the life of a transition, so
    // keying on the instance gives one parse per endpoint instead of one per
    // sampled frame; entries die with the endpoint values.
    private static readonly ConditionalWeakTable<CssValue, CssBoxShadow> ShadowCache = new();

    private static CssValue InterpolateBoxShadowValue(CssValue from, CssValue to, double p)
    {
        var a = from as CssBoxShadow ?? ShadowCache.GetValue(from, static v => CssBoxShadowParser.Parse(v));
        var b = to as CssBoxShadow ?? ShadowCache.GetValue(to, static v => CssBoxShadowParser.Parse(v));

        var count = Math.Max(a.Layers.Count, b.Layers.Count);
        if (count == 0)
        {
            return from; // none → none
        }

        var layers = new CssShadow[count];
        for (var i = 0; i < count; i++)
        {
            var la = i < a.Layers.Count ? a.Layers[i] : null;
            var lb = i < b.Layers.Count ? b.Layers[i] : null;
            // Shorter list pads with the neutral shadow: all-zero lengths,
            // transparent color, inset matching the paired layer (CSS
            // Backgrounds 3 §6 / web-animations-1 shadow list interpolation).
            la ??= NeutralShadow(lb!);
            lb ??= NeutralShadow(la);
            // A pair that disagrees on inset is not interpolable — the whole
            // property falls back to discrete.
            if (la.Inset != lb.Inset)
            {
                return Discrete(from, to, p);
            }

            if (!TryLerpShadow(la, lb, p, out layers[i]!))
            {
                return Discrete(from, to, p);
            }
        }

        return new CssBoxShadow(layers);
    }

    private static CssShadow NeutralShadow(CssShadow paired)
        => new(CssLength.Zero, CssLength.Zero, CssLength.Zero, CssLength.Zero,
            new CssColor(0, 0, 0, 0), paired.Inset);

    private static bool TryLerpShadow(CssShadow a, CssShadow b, double p, out CssShadow? result)
    {
        result = null;
        if (!TryLerpLength(a.OffsetX, b.OffsetX, p, out var ox))
        {
            return false;
        }

        if (!TryLerpLength(a.OffsetY, b.OffsetY, p, out var oy))
        {
            return false;
        }

        if (!TryLerpLength(a.Blur, b.Blur, p, out var blur))
        {
            return false;
        }

        if (!TryLerpLength(a.Spread, b.Spread, p, out var spread))
        {
            return false;
        }
        // Blur radius is non-negative per spec; the endpoints already are, but
        // clamp anyway so an overshooting easing can never paint a negative.
        if (blur!.Value < 0)
        {
            blur = new CssLength(0, blur.Unit);
        }

        CssColor? color;
        if (a.Color is null && b.Color is null)
        {
            color = null; // currentColor at both ends — keep the sentinel
        }
        else if (a.Color is null || b.Color is null)
        {
            // currentColor vs a concrete color can't be resolved at compute
            // time (we don't know the element's `color` here) — discrete.
            return false;
        }
        else
        {
            color = InterpolateColor(a.Color, b.Color, p);
        }

        result = new CssShadow(ox!, oy!, blur, spread!, color, a.Inset);
        return true;
    }

    private static bool TryLerpLength(CssLength a, CssLength b, double p, out CssLength? result)
    {
        if (a.Unit == b.Unit)
        {
            result = new CssLength(Lerp(a.Value, b.Value, p), a.Unit);
            return true;
        }
        if (TryToPx(a, out var apx) && TryToPx(b, out var bpx))
        {
            result = new CssLength(Lerp(apx, bpx, p), CssLengthUnit.Px);
            return true;
        }
        result = null;
        return false;
    }

    // text-shadow is stored typed (CssTextShadow, px-resolved doubles), so no
    // parse cache is needed; pad and lerp per layer like box-shadow but with
    // no inset/spread components.
    private static readonly CssTextShadowLayer NeutralTextShadowLayer = new(0, 0, 0, new CssColor(0, 0, 0, 0));

    private static CssValue InterpolateTextShadow(CssTextShadow a, CssTextShadow b, double p)
    {
        var count = Math.Max(a.Layers.Count, b.Layers.Count);
        if (count == 0)
        {
            return a;
        }

        var layers = new CssTextShadowLayer[count];
        for (var i = 0; i < count; i++)
        {
            var la = i < a.Layers.Count ? a.Layers[i] : NeutralTextShadowLayer;
            var lb = i < b.Layers.Count ? b.Layers[i] : NeutralTextShadowLayer;

            CssColor? color;
            if (la.Color is null && lb.Color is null)
            {
                color = null;
            }
            else if (la.Color is null || lb.Color is null)
            {
                return Discrete(a, b, p);
            }
            else
            {
                color = InterpolateColor(la.Color, lb.Color, p);
            }

            layers[i] = new CssTextShadowLayer(
                Lerp(la.OffsetX, lb.OffsetX, p),
                Lerp(la.OffsetY, lb.OffsetY, p),
                Math.Max(0, Lerp(la.Blur, lb.Blur, p)),
                color);
        }

        return new CssTextShadow(layers);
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
        return new BackgroundPositionAxis(BackgroundEdge.Start, LerpLengthPercentage(from, to, p));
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
