// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Properties;
using Starling.Css.Values;
using static Starling.Css.Values.CssNumericInterpolation;

namespace Starling.Css.Animations;

public static partial class Interpolator
{
    private static bool IsBackgroundList(PropertyId property) => property is
        PropertyId.BackgroundPositionX or PropertyId.BackgroundPositionY or PropertyId.BackgroundSize or PropertyId.ObjectPosition;

    private static CssValue? CombineBackground(PropertyId property, CssValue from, CssValue to, double? progress)
        => property switch
        {
            PropertyId.BackgroundPositionX => CombineLayers(CssBackground.ParsePositionsX(from),
                CssBackground.ParsePositionsX(to), progress, CombineBackgroundPosition),
            PropertyId.BackgroundPositionY => CombineLayers(CssBackground.ParsePositionsY(from),
                CssBackground.ParsePositionsY(to), progress, CombineBackgroundPosition),
            PropertyId.BackgroundSize => CombineLayers(CssBackground.ParseSizes(from),
                CssBackground.ParseSizes(to), progress, CombineBackgroundSize),
            PropertyId.ObjectPosition => CombineObjectPosition(from, to, progress),
            _ => null,
        };

    // Object-position has exactly one pair. Use the same start-edge math
    // as a background layer for each coordinate, including additive effects.
    private static CssValueList? CombineObjectPosition(CssValue from, CssValue to, double? progress)
    {
        if (!TryPosition(from, out var a) || !TryPosition(to, out var b))
        {
            return null;
        }
        return new CssValueList([
            CombineBackgroundPosition(a.X, b.X, progress),
            CombineBackgroundPosition(a.Y, b.Y, progress),
        ]);

        static bool TryPosition(CssValue value, out BackgroundPosition position)
        {
            if (value is CssKeyword { Name: "50% 50%" })
            {
                position = Center;
                return true;
            }
            return CssBackground.TryParsePosition(value is CssValueList list ? list.Values : [value], out position);
        }
    }

    // Web Animations §5.2. Repeat both lists to their least common multiple.
    // If any component cannot combine, the whole property becomes discrete.
    private static CssValue? CombineLayers<T>(T[] from, T[] to, double? progress, Func<T, T, double?, CssValue?> combine)
    {
        if (from.Length == 1 && to.Length == 1)
        {
            return combine(from[0], to[0], progress);
        }
        if (from.Length == 0 || to.Length == 0)
        {
            return null;
        }

        var a = from.Length;
        var b = to.Length;
        while (b != 0)
        {
            (a, b) = (b, a % b);
        }
        var count = (long)(from.Length / a) * to.Length;
        // Coprime counts can otherwise expand a modest pair of declarations
        // into billions of layers on each frame.
        if (count > 65_536 && count > Math.Max(from.Length, to.Length))
        {
            return null;
        }

        var layers = new CssValue[(int)count];
        for (var i = 0; i < layers.Length; i++)
        {
            if (combine(from[i % from.Length], to[i % to.Length], progress) is not { } layer)
            {
                return null;
            }
            layers[i] = layer;
        }

        return CssBackground.JoinLayers(layers);
    }

    // CSS Values §8.4. The two coordinates must share an origin before
    // their length and percentage terms can be combined.
    private static CssValue CombineBackgroundPosition(BackgroundPositionAxis from, BackgroundPositionAxis to, double? progress)
    {
        if (from.Calculation is not null || to.Calculation is not null)
        {
            return new CssCalc(CombinePositionCalculation(from, to, progress));
        }
        var start = from.Edge == BackgroundEdge.Start ? from.Offset : from.Offset.FromOppositeEdge();
        var end = to.Edge == BackgroundEdge.Start ? to.Offset : to.Offset.FromOppositeEdge();
        return CombineBackgroundLength(start, end, progress, signed: true);
    }

    private static CalcBinary CombinePositionCalculation(BackgroundPositionAxis from, BackgroundPositionAxis to, double? progress)
    {
        var a = from.FromStart();
        var b = to.FromStart();
        if (progress is { } t)
        {
            a = new CalcBinary(CalcOperator.Multiply, new CalcNumber(1 - t), a, a.Type);
            b = new CalcBinary(CalcOperator.Multiply, new CalcNumber(t), b, b.Type);
        }
        return new CalcBinary(CalcOperator.Add, a, b, NumericType.LengthPercentage);
    }

    private static CssValue? CombineBackgroundSize(BackgroundSize from, BackgroundSize to, double? progress)
    {
        if (from is not BackgroundSize.Explicit a || to is not BackgroundSize.Explicit b)
        {
            return (from, to) switch
            {
                (BackgroundSize.Cover, BackgroundSize.Cover) => new CssKeyword("cover"),
                (BackgroundSize.Contain, BackgroundSize.Contain) => new CssKeyword("contain"),
                _ => null,
            };
        }

        if (a.Width.IsAuto != b.Width.IsAuto || a.Height.IsAuto != b.Height.IsAuto)
        {
            return null;
        }

        var width = a.Width.Length is { } aw && b.Width.Length is { } bw
            ? CombineBackgroundLength(aw, bw, progress, signed: false)
            : new CssKeyword("auto");
        return a.Height.Length is { } ah && b.Height.Length is { } bh
            ? new CssValueList([width, CombineBackgroundLength(ah, bh, progress, signed: false)])
            : width;
    }

    private static CssValue CombineBackgroundLength(LinearLengthPercentage from, LinearLengthPercentage to, double? progress, bool signed)
        => CombineLengthPercentage(from, to, progress, signed).ToCssValue();
}
