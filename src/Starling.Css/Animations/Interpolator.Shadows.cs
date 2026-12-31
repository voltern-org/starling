// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Css.Values;

namespace Starling.Css.Animations;

public static partial class Interpolator
{
    // A box-shadow in the cascade is a raw value tree. The same endpoints
    // survive many frames, so keep the parsed layers for their lifetime.
    private static readonly ConditionalWeakTable<CssValue, CssBoxShadow> ShadowCache = new();

    private static CssBoxShadow BoxShadow(CssValue value) =>
        value as CssBoxShadow ?? ShadowCache.GetValue(value, static raw => CssBoxShadowParser.Parse(raw));

    // Resolve currentcolor for the element, outside the shared endpoint cache.
    internal static CssValue ShadowEndpoint(CssValue value, CssColor color)
    {
        if (value is CssTextShadow text)
        {
            CssTextShadowLayer[]? layers = null;
            for (var i = 0; i < text.Layers.Count; i++)
            {
                var layer = text.Layers[i];
                if (layer.Color is null)
                {
                    (layers ??= [.. text.Layers])[i] = layer with { Color = color };
                }
            }
            return layers is null ? text : new CssTextShadow(layers);
        }

        var box = BoxShadow(value);
        CssShadow[]? resolved = null;
        for (var i = 0; i < box.Layers.Count; i++)
        {
            var layer = box.Layers[i];
            if (layer.Color is null)
            {
                (resolved ??= [.. box.Layers])[i] = layer with { Color = color };
            }
        }
        return resolved is null ? box : new CssBoxShadow(resolved);
    }

    // Web Animations §5.3. Addition concatenates. Interpolation and
    // accumulation match layers by index, padding the shorter list.
    private static CssBoxShadow AddBoxShadows(CssValue from, CssValue to) =>
        new([.. BoxShadow(from).Layers, .. BoxShadow(to).Layers]);

    private static readonly CssShadow EmptyBoxShadow = new(
        CssLength.Zero, CssLength.Zero, CssLength.Zero, CssLength.Zero, CssColor.Transparent, false);

    private static CssValue? CombineBoxShadows(CssValue from, CssValue to, double? progress)
    {
        var a = BoxShadow(from);
        var b = BoxShadow(to);
        var count = Math.Max(a.Layers.Count, b.Layers.Count);
        if (count == 0)
        {
            return from;
        }

        var layers = new CssShadow[count];
        for (var i = 0; i < count; i++)
        {
            var left = i < a.Layers.Count ? a.Layers[i] : null;
            var right = i < b.Layers.Count ? b.Layers[i] : null;
            if (left is not null && right is not null && left.Inset != right.Inset)
            {
                return null;
            }

            var inset = left?.Inset ?? right!.Inset;
            left ??= EmptyBoxShadow;
            right ??= EmptyBoxShadow;
            if (CombineShadow(left, right, progress, inset) is not { } result)
            {
                return null;
            }
            layers[i] = result;
        }
        return new CssBoxShadow(layers);
    }

    private static CssShadow? CombineShadow(CssShadow left, CssShadow right, double? progress, bool inset)
    {
        if (!ShadowColor(left.Color, right.Color, progress, out var color)
            || !LengthPair(left.OffsetX, right.OffsetX, out var x)
            || !LengthPair(left.OffsetY, right.OffsetY, out var y)
            || !LengthPair(left.Blur, right.Blur, out var blur)
            || !LengthPair(left.Spread, right.Spread, out var spread))
        {
            return null;
        }

        var result = ShadowGeometry((x.A, y.A, blur.A, spread.A), (x.B, y.B, blur.B, spread.B), progress);
        return new CssShadow(new(result.X, x.Unit), new(result.Y, y.Unit),
            new(result.Blur, blur.Unit), new(result.Spread, spread.Unit), color, inset);
    }

    private static bool LengthPair(CssLength a, CssLength b, out (double A, double B, CssLengthUnit Unit) pair)
    {
        if (a.Unit == b.Unit)
        {
            pair = (a.Value, b.Value, a.Unit);
            return true;
        }
        if (TryToPx(a, out var x) && TryToPx(b, out var y))
        {
            pair = (x, y, CssLengthUnit.Px);
            return true;
        }
        pair = default;
        return false;
    }

    private static readonly CssTextShadowLayer EmptyTextShadow = new(0, 0, 0, CssColor.Transparent);

    private static CssTextShadow? CombineTextShadows(CssTextShadow a, CssTextShadow b, double? progress)
    {
        var count = Math.Max(a.Layers.Count, b.Layers.Count);
        if (count == 0)
        {
            return a;
        }

        var layers = new CssTextShadowLayer[count];
        for (var i = 0; i < count; i++)
        {
            var left = i < a.Layers.Count ? a.Layers[i] : EmptyTextShadow;
            var right = i < b.Layers.Count ? b.Layers[i] : EmptyTextShadow;
            if (!ShadowColor(left.Color, right.Color, progress, out var color))
            {
                return null;
            }

            var result = ShadowGeometry((left.OffsetX, left.OffsetY, left.Blur, 0),
                (right.OffsetX, right.OffsetY, right.Blur, 0), progress);
            layers[i] = new CssTextShadowLayer(result.X, result.Y, result.Blur, color);
        }
        return new CssTextShadow(layers);
    }

    private static bool ShadowColor(CssColor? a, CssColor? b, double? progress, out CssColor? result)
    {
        if (a is null || b is null)
        {
            result = null;
            return a is null && b is null;
        }
        result = progress is { } p ? InterpolateColor(a, b, p) : AddColors(a, b);
        return true;
    }

    private static (double X, double Y, double Blur, double Spread) ShadowGeometry(
        (double X, double Y, double Blur, double Spread) a,
        (double X, double Y, double Blur, double Spread) b, double? progress)
    {
#if STARLING_BLOOD_ENGINE
        Span<double> values = stackalloc double[] { progress ?? double.NaN, a.X, a.Y, a.Blur, a.Spread, b.X, b.Y, b.Blur, b.Spread };
        if (Starling.Codecs.BloodNative.TryAnimationSample(values, 6))
        {
            return (values[0], values[1], values[2], values[3]);
        }
#endif
        return progress is { } p
            ? (Lerp(a.X, b.X, p), Lerp(a.Y, b.Y, p), Math.Max(0, Lerp(a.Blur, b.Blur, p)), Lerp(a.Spread, b.Spread, p))
            : (a.X + b.X, a.Y + b.Y, Math.Max(0, a.Blur + b.Blur), a.Spread + b.Spread);
    }
}
