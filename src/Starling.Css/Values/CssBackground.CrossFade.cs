// SPDX-License-Identifier: Apache-2.0
using Starling.Common.Image;

namespace Starling.Css.Values;

public static partial class CssBackground
{
    // CSS Images 4 §2.6 keeps explicit percentages at computed-value time.
    // Normalize their order and range here. Rendering distributes weights.
    internal static CssFunctionValue ComputeCrossFade(CssFunctionValue fade)
    {
        CssValue[]? changed = null;
        for (var i = 0; i < fade.Arguments.Count; i++)
        {
            if (fade.Arguments[i] is not CssValueList { Values: [var first, var last] })
            {
                continue;
            }

            var weight = first as CssPercentage ?? last as CssPercentage;
            if (weight is null || (ReferenceEquals(last, weight) && weight.Value is >= 0 and <= 100))
            {
                continue;
            }

            changed ??= [.. fade.Arguments];
            var source = ReferenceEquals(first, weight) ? last : first;
            changed[i] = new CssValueList([source, new CssPercentage(Math.Clamp(weight.Value, 0, 100))]);
        }

        return changed is null ? fade : new CssFunctionValue(fade.Name, changed);
    }

    private static BackgroundImage? SolidImage(CssValue color) => color switch
    {
        CssColor concrete => new BackgroundImage.Solid(concrete),
        CssKeyword { Name: var name } when name.Equals("currentcolor", StringComparison.OrdinalIgnoreCase)
            => new BackgroundImage.Solid(null),
        CssKeyword { Name: var name } when SystemColors.TryGet(name, out var system)
            => new BackgroundImage.Solid(system),
        CssFunctionValue { Name: "light-dark", Arguments: [var light, _] } => SolidImage(light),
        _ => null,
    };

    private static BackgroundImage ParseCrossFade(CssFunctionValue fade)
    {
        var count = fade.Arguments.Count;
        if (count == 0)
        {
            return BackgroundImage.None.Instance;
        }

        var parts = new CrossFadePart[count];
        Span<double> weights = count <= 32 ? stackalloc double[count] : new double[count];
        for (var i = 0; i < count; i++)
        {
            var source = fade.Arguments[i];
            weights[i] = double.NaN;
            if (source is CssValueList { Values: [var first, var last] })
            {
                var before = first is CssPercentage or CssCalc;
                source = before ? last : first;
                if ((before ? first : last) is CssPercentage weight)
                {
                    weights[i] = Math.Clamp(weight.Value / 100, 0, 1);
                }
            }

            var image = SolidImage(source) ?? ParseImage(source);
            if (image is BackgroundImage.None)
            {
                return image;
            }
            parts[i] = new CrossFadePart(image, 0);
        }

        NormalizeWeights(weights);
        for (var i = 0; i < count; i++)
        {
            parts[i] = parts[i] with { Weight = weights[i] };
        }
        return new BackgroundImage.CrossFade(parts);
    }

    /// <summary>The natural dimensions of a cross-fade. The scratch buffer
    /// contains weight, width, height triples. Use NaN for both dimensions
    /// of each color or image without natural dimensions.</summary>
    public static NaturalSize CrossFadeSize(Span<double> sizes)
    {
        if (sizes.Length % 3 != 0)
        {
            throw new ArgumentException("Expected weight, width, height triples.", nameof(sizes));
        }
#if STARLING_BLOOD_ENGINE
        if (Starling.Codecs.BloodNative.TryCrossFadeInputs(sizes, 1))
        {
            return NaturalSize.Partial(sizes[0], sizes[1], null);
        }
#endif
        double total = 0, width = 0, height = 0;
        for (var i = 0; i < sizes.Length; i += 3)
        {
            var weight = sizes[i];
            if (weight > 0 && sizes[i + 1] >= 0 && sizes[i + 2] >= 0)
            {
                width += weight * sizes[i + 1];
                height += weight * sizes[i + 2];
                total += weight;
            }
        }

        return total > 0 ? NaturalSize.Partial(width / total, height / total, null) : default;
    }

    private static void NormalizeWeights(Span<double> weights)
    {
#if STARLING_BLOOD_ENGINE
        if (Starling.Codecs.BloodNative.TryCrossFadeInputs(weights, 0))
        {
            return;
        }
#endif
        var total = 0d;
        var omitted = 0;
        foreach (var weight in weights)
        {
            if (double.IsNaN(weight))
            {
                omitted++;
            }
            else
            {
                total += weight;
            }
        }

        var implied = omitted > 0 && total < 1 ? (1 - total) / omitted : 0;
        var divisor = Math.Max(total, 1);
        foreach (ref var weight in weights)
        {
            weight = double.IsNaN(weight) ? implied : weight / divisor;
        }
    }
}
