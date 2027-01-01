// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Properties;
using Starling.Css.Transforms;
using Starling.Css.Values;
using static Starling.Css.Values.CssNumericInterpolation;

namespace Starling.Css.Animations;

public static partial class Interpolator
{
    // CSS Transforms 2: the individual transform properties, perspective and
    // the transform origins interpolate, add and accumulate with rules of
    // their own. They also canonicalize endpoints: `none` is the identity for
    // translate, scale and rotate even at progress 0 and 1.
    private static bool TryInterpolateIndividualProperty(
        PropertyId property, CssValue from, CssValue to, double progress, out CssValue result)
    {
        switch (property)
        {
            case PropertyId.Translate:
                result = InterpolateTranslateValue(from, to, progress) ?? Discrete(from, to, progress);
                return true;
            case PropertyId.Scale:
                result = InterpolateScaleValue(from, to, progress) ?? Discrete(from, to, progress);
                return true;
            case PropertyId.Rotate:
                result = InterpolateRotateValue(from, to, progress) ?? Discrete(from, to, progress);
                return true;
            case PropertyId.Perspective:
                result = InterpolatePerspectiveValue(from, to, progress) ?? Discrete(from, to, progress);
                return true;
            case PropertyId.TransformOrigin or PropertyId.PerspectiveOrigin:
                result = InterpolateOriginValue(property, from, to, progress) ?? Discrete(from, to, progress);
                return true;
            default:
                result = from;
                return false;
        }
    }

    // ---- translate ---------------------------------------------------------

    private static CssValue? InterpolateTranslateValue(CssValue from, CssValue to, double progress)
    {
        if (!TryTranslateValue(from, out var a) || !TryTranslateValue(to, out var b))
        {
            return null;
        }

        if (a is null && b is null)
        {
            return new CssKeyword("none");
        }

        if (a is null)
        {
            a = ZeroTranslateLike(b!);
        }
        else if (b is null)
        {
            b = ZeroTranslateLike(a);
        }

        return new TranslateValue(
            LerpLengthPercentageValue(a!.X, b!.X, progress),
            LerpLengthPercentageValue(a.Y, b.Y, progress),
            LerpTranslateZ(a.Z, b.Z, progress));
    }

    private static CssValue? AddTranslateValue(CssValue underlying, CssValue value)
    {
        if (!TryTranslateValue(underlying, out var a) || !TryTranslateValue(value, out var b))
        {
            return null;
        }

        if (a is null || b is null)
        {
            return (CssValue?)a ?? (CssValue?)b ?? new CssKeyword("none");
        }

        return new TranslateValue(
            AddLengthPercentage(a.X, b.X),
            AddLengthPercentage(a.Y, b.Y),
            AddLength(a.Z, b.Z));
    }

    private static bool TryTranslateValue(CssValue value, out TranslateValue? result)
    {
        result = TransformParser.AsTranslate(value);
        return result is not null || TransformParser.IsNone(value);
    }

    private static TranslateValue ZeroTranslateLike(TranslateValue value)
        => new(ZeroLike(value.X), ZeroLike(value.Y), CssLength.Zero);

    private static LengthPercentage ZeroLike(LengthPercentage value) => value switch
    {
        LengthPercentage.Percent => new LengthPercentage.Percent(0),
        LengthPercentage.Mixed => new LengthPercentage.Mixed(new CssCalc(new CalcBinary(
            CalcOperator.Add,
            new CalcLength(0, CssLengthUnit.Px),
            new CalcPercentage(0),
            NumericType.LengthPercentage))),
        _ => LengthPercentage.Zero,
    };

    private static LengthPercentage LerpLengthPercentageValue(LengthPercentage from, LengthPercentage to, double progress)
    {
        if (from is LengthPercentage.Fixed a && to is LengthPercentage.Fixed b)
        {
            var length = a.Length.Unit == b.Length.Unit
                ? new CssLength(Lerp(a.Length.Value, b.Length.Value, progress), a.Length.Unit)
                : TryToPx(a.Length, out var apx) && TryToPx(b.Length, out var bpx)
                    ? new CssLength(Lerp(apx, bpx, progress), CssLengthUnit.Px)
                    : a.Length;
            return new LengthPercentage.Fixed(length);
        }

        if (from is LengthPercentage.Percent pa && to is LengthPercentage.Percent pb)
        {
            return new LengthPercentage.Percent(Lerp(pa.Value, pb.Value, progress));
        }

        if (!TryLinearComponents(from, out var ax, out var ay) || !TryLinearComponents(to, out var bx, out var by))
        {
            return new LengthPercentage.Mixed(new CssCalc(new CalcBinary(
                CalcOperator.Add,
                WeightedCalc(from, 1 - progress),
                WeightedCalc(to, progress),
                NumericType.LengthPercentage)));
        }

        var px = Lerp(ax, bx, progress);
        var percent = Lerp(ay, by, progress);
        var mixedEndpoints = from is LengthPercentage.Mixed || to is LengthPercentage.Mixed;
        return MakeLengthPercentage(px, percent, preferPxFirst: mixedEndpoints || Math.Abs(px) >= Math.Abs(percent));
    }

    private static LengthPercentage AddLengthPercentage(LengthPercentage left, LengthPercentage right)
    {
        if (left is LengthPercentage.Fixed a && right is LengthPercentage.Fixed b)
        {
            var length = a.Length.Unit == b.Length.Unit
                ? new CssLength(a.Length.Value + b.Length.Value, a.Length.Unit)
                : TryToPx(a.Length, out var apx) && TryToPx(b.Length, out var bpx)
                    ? new CssLength(apx + bpx, CssLengthUnit.Px)
                    : a.Length;
            return new LengthPercentage.Fixed(length);
        }

        if (left is LengthPercentage.Percent pa && right is LengthPercentage.Percent pb)
        {
            return new LengthPercentage.Percent(pa.Value + pb.Value);
        }

        if (!TryLinearComponents(left, out var ax, out var ay) || !TryLinearComponents(right, out var bx, out var by))
        {
            return left;
        }

        return MakeLengthPercentage(ax + bx, ay + by, preferPxFirst: true);
    }

    private static LengthPercentage MakeLengthPercentage(double px, double percent, bool preferPxFirst)
    {
        if (px == 0)
        {
            return new LengthPercentage.Percent(percent);
        }

        var calc = MakeMixedCalc(px, percent, preferPxFirst);
        return new LengthPercentage.Mixed(new CssCalc(calc));
    }

    private static CalcBinary MakeMixedCalc(double px, double percent, bool preferPxFirst)
    {
        var lengthNode = new CalcLength(px, CssLengthUnit.Px);
        var percentNode = new CalcPercentage(percent);
        if (preferPxFirst)
        {
            if (percent < 0)
            {
                return new CalcBinary(CalcOperator.Subtract, lengthNode, new CalcPercentage(-percent), NumericType.LengthPercentage);
            }

            return new CalcBinary(CalcOperator.Add, lengthNode, percentNode, NumericType.LengthPercentage);
        }

        if (px < 0)
        {
            return new CalcBinary(CalcOperator.Subtract, percentNode, new CalcLength(-px, CssLengthUnit.Px), NumericType.LengthPercentage);
        }

        return new CalcBinary(CalcOperator.Add, percentNode, lengthNode, NumericType.LengthPercentage);
    }

    private static bool TryLinearComponents(LengthPercentage value, out double px, out double percent)
    {
        switch (value)
        {
            case LengthPercentage.Fixed fixedValue:
                px = TransformContext.ToPx(fixedValue.Length);
                percent = 0;
                return true;
            case LengthPercentage.Percent percentValue:
                px = 0;
                percent = percentValue.Value;
                return true;
            case LengthPercentage.Mixed mixed when mixed.Calc.TryLengthPercentage(out var components):
                px = components.Px;
                percent = components.Percent;
                return true;
            default:
                px = 0;
                percent = 0;
                return false;
        }
    }

    private static CalcNode WeightedCalc(LengthPercentage value, double weight)
    {
        CalcNode node = value switch
        {
            LengthPercentage.Fixed fixedValue => new CalcLength(fixedValue.Length.Value, fixedValue.Length.Unit),
            LengthPercentage.Percent percentValue => new CalcPercentage(percentValue.Value),
            LengthPercentage.Mixed mixed => mixed.Calc.Expression,
            _ => new CalcNumber(0),
        };
        return weight == 1 ? node : new CalcBinary(CalcOperator.Multiply, node, new CalcNumber(weight), node.Type);
    }

    private static CssLength LerpTranslateZ(CssLength a, CssLength b, double progress)
    {
        if (a.Unit == b.Unit)
        {
            return new CssLength(Lerp(a.Value, b.Value, progress), a.Unit);
        }

        return TryToPx(a, out var apx) && TryToPx(b, out var bpx)
            ? new CssLength(Lerp(apx, bpx, progress), CssLengthUnit.Px)
            : a;
    }

    private static CssLength AddLength(CssLength a, CssLength b)
    {
        if (a.Unit == b.Unit)
        {
            return new CssLength(a.Value + b.Value, a.Unit);
        }

        return new CssLength(TransformContext.ToPx(a) + TransformContext.ToPx(b), CssLengthUnit.Px);
    }

    // ---- scale -------------------------------------------------------------

    private static CssValue? InterpolateScaleValue(CssValue from, CssValue to, double progress)
    {
        if (!TryScaleValue(from, out var a) || !TryScaleValue(to, out var b))
        {
            return null;
        }

        if (a is null && b is null)
        {
            return new CssKeyword("none");
        }

        a ??= new ScaleValue(1, 1, 1);
        b ??= new ScaleValue(1, 1, 1);
        return new ScaleValue(
            Lerp(a.X, b.X, progress),
            Lerp(a.Y, b.Y, progress),
            Lerp(a.Z, b.Z, progress));
    }

    private static bool TryScaleValue(CssValue value, out ScaleValue? result)
    {
        result = TransformParser.AsScale(value);
        return result is not null || TransformParser.IsNone(value);
    }

    // ---- rotate ------------------------------------------------------------

    private static CssValue? InterpolateRotateValue(CssValue from, CssValue to, double progress)
    {
        if (!TryRotateValue(from, out var a) || !TryRotateValue(to, out var b))
        {
            return null;
        }

        if (a is null && b is null)
        {
            return new CssKeyword("none");
        }

        if (a is null)
        {
            a = NormalizeRotate(b!) with { Angle = Degrees(0) };
        }
        else if (b is null)
        {
            b = NormalizeRotate(a) with { Angle = Degrees(0) };
        }

        a = NormalizeRotate(a!);
        b = NormalizeRotate(b!);

        if (SameRotateAxis(a, b) || a.Angle.InDegrees == 0 || b.Angle.InDegrees == 0)
        {
            var axis = a.Angle.InDegrees == 0 && !SameRotateAxis(a, b) ? b
                : b.Angle.InDegrees == 0 && !SameRotateAxis(a, b) ? a
                : a.Angle.InDegrees == 0 && b.Angle.InDegrees == 0 && !SameRotateAxis(a, b) ? new RotateValue(0, 0, 1, a.Angle)
                : a;
            var angle = Lerp(a.Angle.InDegrees, b.Angle.InDegrees, progress);
            return new RotateValue(axis.AxisX, axis.AxisY, axis.AxisZ, Degrees(angle));
        }

        var blended = Slerp(ToQuaternion(a), ToQuaternion(b), progress);
        return FromQuaternion(blended);
    }

    private static bool TryRotateValue(CssValue value, out RotateValue? result)
    {
        result = TransformParser.AsRotate(value);
        return result is not null || TransformParser.IsNone(value);
    }

    private static RotateValue NormalizeRotate(RotateValue value)
    {
        var length = Math.Sqrt((value.AxisX * value.AxisX) + (value.AxisY * value.AxisY) + (value.AxisZ * value.AxisZ));
        if (length == 0 || !double.IsFinite(length))
        {
            return new RotateValue(0, 0, 1, value.Angle);
        }

        return new RotateValue(value.AxisX / length, value.AxisY / length, value.AxisZ / length, value.Angle);
    }

    private static bool SameRotateAxis(RotateValue a, RotateValue b)
    {
        const double Epsilon = 1e-9;
        return Math.Abs(a.AxisX - b.AxisX) < Epsilon
            && Math.Abs(a.AxisY - b.AxisY) < Epsilon
            && Math.Abs(a.AxisZ - b.AxisZ) < Epsilon;
    }

    private static (double X, double Y, double Z, double W) ToQuaternion(RotateValue value)
    {
        var (sin, cos) = Math.SinCos(value.Angle.InRadians / 2);
        return (value.AxisX * sin, value.AxisY * sin, value.AxisZ * sin, cos);
    }

    private static RotateValue FromQuaternion((double X, double Y, double Z, double W) q)
    {
        var w = Math.Clamp(q.W, -1, 1);
        var angle = 2 * Math.Acos(w);
        var sin = Math.Sqrt(Math.Max(0, 1 - (w * w)));
        if (sin < 1e-12)
        {
            return new RotateValue(0, 0, 1, Degrees(0));
        }

        var x = q.X / sin;
        var y = q.Y / sin;
        var z = q.Z / sin;
        const double Epsilon = 1e-9;
        if (Math.Abs(y) < Epsilon && Math.Abs(z) < Epsilon)
        {
            (x, angle) = CanonicalAxis(x, angle);
            return new RotateValue(x, 0, 0, Degrees(angle * 180 / Math.PI));
        }

        if (Math.Abs(x) < Epsilon && Math.Abs(z) < Epsilon)
        {
            (y, angle) = CanonicalAxis(y, angle);
            return new RotateValue(0, y, 0, Degrees(angle * 180 / Math.PI));
        }

        if (Math.Abs(x) < Epsilon && Math.Abs(y) < Epsilon)
        {
            (z, angle) = CanonicalAxis(z, angle);
            return new RotateValue(0, 0, z, Degrees(angle * 180 / Math.PI));
        }

        return new RotateValue(x, y, z, Degrees(angle * 180 / Math.PI));

        // A single axis keeps its positive direction. A negative axis turns the
        // angle through the full turn, and a positive axis folds an obtuse
        // angle back into (-180, 180].
        static (double Axis, double Angle) CanonicalAxis(double axis, double angle)
        {
            if (axis < 0)
            {
                return (-axis, (2 * Math.PI) - angle);
            }

            return (axis, angle > Math.PI ? angle - (2 * Math.PI) : angle);
        }
    }

    private static (double X, double Y, double Z, double W) Slerp(
        (double X, double Y, double Z, double W) a,
        (double X, double Y, double Z, double W) b,
        double progress)
    {
        var product = Math.Clamp((a.X * b.X) + (a.Y * b.Y) + (a.Z * b.Z) + (a.W * b.W), -1, 1);
        if (product < 0)
        {
            b = (-b.X, -b.Y, -b.Z, -b.W);
            product = -product;
        }

        if (Math.Abs(product - 1) < 1e-12)
        {
            return a;
        }

        var theta = Math.Acos(product);
        var sinTheta = Math.Sqrt(Math.Max(0, 1 - (product * product)));
        if (sinTheta < 1e-12)
        {
            return a;
        }

        var weight = Math.Sin(progress * theta) / sinTheta;
        var ka = Math.Cos(progress * theta) - (product * weight);
        return (
            (a.X * ka) + (b.X * weight),
            (a.Y * ka) + (b.Y * weight),
            (a.Z * ka) + (b.Z * weight),
            (a.W * ka) + (b.W * weight));
    }

    private static CssAngle Degrees(double value) => new(value, CssAngleUnit.Degrees);

    // ---- perspective -------------------------------------------------------

    private static CssLength? InterpolatePerspectiveValue(CssValue from, CssValue to, double progress)
    {
        if (from is not CssLength a || to is not CssLength b)
        {
            return null;
        }

        if (a.Unit == b.Unit)
        {
            return new CssLength(Math.Max(0, Lerp(a.Value, b.Value, progress)), a.Unit);
        }

        if (TryToPx(a, out var apx) && TryToPx(b, out var bpx))
        {
            return new CssLength(Math.Max(0, Lerp(apx, bpx, progress)), CssLengthUnit.Px);
        }

        return null;
    }

    // ---- transform-origin and perspective-origin ---------------------------

    private readonly record struct OriginComponents(
        LinearLengthPercentage X, LinearLengthPercentage Y, double Z, bool HasZ);

    private static CssValueList? InterpolateOriginValue(PropertyId property, CssValue from, CssValue to, double progress)
    {
        if (!TryParseOrigin(property, from, out var a) || !TryParseOrigin(property, to, out var b))
        {
            return null;
        }

        var x = CombineLengthPercentage(a.X, b.X, progress, signed: true);
        var y = CombineLengthPercentage(a.Y, b.Y, progress, signed: true);
        if (property == PropertyId.PerspectiveOrigin)
        {
            return OriginValue(x, y, 0, hasZ: false);
        }

        var z = Lerp(a.Z, b.Z, progress);
        var hasZ = progress == 0 ? a.HasZ : progress == 1 ? b.HasZ : a.HasZ || b.HasZ;
        return OriginValue(x, y, z, hasZ);
    }

    private static CssValueList? AddOriginValue(PropertyId property, CssValue underlying, CssValue value)
    {
        if (!TryParseOrigin(property, underlying, out var a) || !TryParseOrigin(property, value, out var b))
        {
            return null;
        }

        var x = CombineLengthPercentage(a.X, b.X, null, signed: true);
        var y = CombineLengthPercentage(a.Y, b.Y, null, signed: true);
        if (property == PropertyId.PerspectiveOrigin)
        {
            return OriginValue(x, y, 0, hasZ: false);
        }

        return OriginValue(x, y, a.Z + b.Z, a.HasZ || b.HasZ);
    }

    private static CssValueList OriginValue(LinearLengthPercentage x, LinearLengthPercentage y, double z, bool hasZ)
    {
        if (hasZ)
        {
            return new CssValueList([x.ToCssValue(), y.ToCssValue(), new CssLength(z, CssLengthUnit.Px)]);
        }

        return new CssValueList([x.ToCssValue(), y.ToCssValue()]);
    }

    private static bool TryParseOrigin(PropertyId property, CssValue value, out OriginComponents result)
    {
        if (value is CssKeyword keyword)
        {
            if (keyword.Name == "50% 50% 0")
            {
                result = new OriginComponents(
                    LinearLengthPercentage.Percentage(50),
                    LinearLengthPercentage.Percentage(50),
                    0,
                    HasZ: false);
                return true;
            }

            if (keyword.Name == "50% 50%")
            {
                result = new OriginComponents(
                    LinearLengthPercentage.Percentage(50),
                    LinearLengthPercentage.Percentage(50),
                    0,
                    HasZ: false);
                return true;
            }

            return TryParsePosition([keyword], out result);
        }

        if (property == PropertyId.PerspectiveOrigin)
        {
            return TryParsePosition(value is CssValueList list ? list.Values : [value], out result);
        }

        return TryParseTransformOrigin(value is CssValueList transformList ? transformList.Values : [value], out result);

        static bool TryParsePosition(IReadOnlyList<CssValue> items, out OriginComponents components)
        {
            components = default;
            if (items.Count is < 1 or > 4)
            {
                return false;
            }

            LinearLengthPercentage? x = null;
            LinearLengthPercentage? y = null;
            var index = 0;
            while (index < items.Count)
            {
                var token = items[index];
                if (token is CssKeyword { Name: "center" })
                {
                    if (x is null)
                    {
                        x = LinearLengthPercentage.Percentage(50);
                    }
                    else if (y is null)
                    {
                        y = LinearLengthPercentage.Percentage(50);
                    }
                    else
                    {
                        return false;
                    }

                    index++;
                    continue;
                }

                if (token is CssKeyword { Name: var name } && name is "left" or "right" or "top" or "bottom")
                {
                    var horizontal = name is "left" or "right";
                    LinearLengthPercentage offset;
                    if (index + 1 < items.Count && TryLinear(items[index + 1], out var parsedOffset))
                    {
                        offset = name is "right" or "bottom" ? parsedOffset.FromOppositeEdge() : parsedOffset;
                        index += 2;
                    }
                    else
                    {
                        offset = name is "left" or "top"
                            ? LinearLengthPercentage.Percentage(0)
                            : LinearLengthPercentage.Percentage(100);
                        index++;
                    }

                    if (horizontal)
                    {
                        if (x is not null)
                        {
                            return false;
                        }

                        x = offset;
                    }
                    else
                    {
                        if (y is not null)
                        {
                            return false;
                        }

                        y = offset;
                    }

                    continue;
                }

                if (TryLinear(token, out var bare))
                {
                    if (x is null)
                    {
                        x = bare;
                    }
                    else if (y is null)
                    {
                        y = bare;
                    }
                    else
                    {
                        return false;
                    }

                    index++;
                    continue;
                }

                return false;
            }

            components = new OriginComponents(
                x ?? LinearLengthPercentage.Percentage(50),
                y ?? LinearLengthPercentage.Percentage(50),
                0,
                HasZ: false);
            return true;
        }

        static bool TryParseTransformOrigin(IReadOnlyList<CssValue> items, out OriginComponents components)
        {
            components = default;
            if (items.Count is < 1 or > 3)
            {
                return false;
            }

            if (items.Count is 2 or 3 && TryLinear(items[0], out var firstLinear) && TryLinear(items[1], out var secondLinear))
            {
                var zValue = 0d;
                var hasZ = false;
                if (items.Count == 3)
                {
                    if (!TryLengthPx(items[2], out zValue))
                    {
                        return false;
                    }

                    hasZ = true;
                }

                components = new OriginComponents(firstLinear, secondLinear, zValue, hasZ);
                return true;
            }

            if (items.Count == 1 && TryLinear(items[0], out var onlyLinear))
            {
                components = new OriginComponents(
                    onlyLinear,
                    LinearLengthPercentage.Percentage(50),
                    0,
                    HasZ: false);
                return true;
            }

            if (items.Count == 3 && TryAxisKeyword(items[0], out var firstAxis, out var firstValue)
                && TryAxisKeyword(items[1], out var secondAxis, out var secondValue)
                && TryLengthPx(items[2], out var z))
            {
                if (firstAxis == secondAxis)
                {
                    return false;
                }

                components = new OriginComponents(
                    firstAxis == 0 ? firstValue : secondValue,
                    firstAxis == 1 ? firstValue : secondValue,
                    z,
                    HasZ: true);
                return true;
            }

            return TryParsePosition(items, out components);
        }
    }

    private static bool TryAxisKeyword(CssValue value, out int axis, out LinearLengthPercentage result)
    {
        switch (value)
        {
            case CssKeyword { Name: "center" }:
                axis = 0;
                result = LinearLengthPercentage.Percentage(50);
                return true;
            case CssKeyword { Name: "left" }:
                axis = 0;
                result = LinearLengthPercentage.Percentage(0);
                return true;
            case CssKeyword { Name: "right" }:
                axis = 0;
                result = LinearLengthPercentage.Percentage(100);
                return true;
            case CssKeyword { Name: "top" }:
                axis = 1;
                result = LinearLengthPercentage.Percentage(0);
                return true;
            case CssKeyword { Name: "bottom" }:
                axis = 1;
                result = LinearLengthPercentage.Percentage(100);
                return true;
            default:
                axis = 0;
                result = default;
                return false;
        }
    }

    private static bool TryLinear(CssValue value, out LinearLengthPercentage result)
    {
        switch (value)
        {
            case CssLength length:
                result = LinearLengthPercentage.Length(TransformContext.ToPx(length));
                return true;
            case CssPercentage percentage:
                result = LinearLengthPercentage.Percentage(percentage.Value);
                return true;
            case CssNumber { Value: 0 }:
                result = LinearLengthPercentage.Zero;
                return true;
            case CssCalc calc:
                if (calc.TryLengthPercentage(out var components))
                {
                    result = components.Percent == 0
                        ? LinearLengthPercentage.Length(components.Px)
                        : components.Px == 0
                            ? LinearLengthPercentage.Percentage(components.Percent)
                            : LinearLengthPercentage.Sum(components.Px, components.Percent);
                    return true;
                }

                if (calc.Expression is CalcLength calcLength)
                {
                    result = LinearLengthPercentage.Length(TransformContext.ToPx(new CssLength(calcLength.Value, calcLength.Unit)));
                    return true;
                }

                if (calc.Expression is CalcPercentage calcPercentage)
                {
                    result = LinearLengthPercentage.Percentage(calcPercentage.Value);
                    return true;
                }

                if (CssCalcResolver.Resolve(calc, CssResolutionContext.Default) is CssLength resolvedLength)
                {
                    result = LinearLengthPercentage.Length(TransformContext.ToPx(resolvedLength));
                    return true;
                }

                result = default;
                return false;
            default:
                result = default;
                return false;
        }
    }

    private static bool TryLengthPx(CssValue value, out double px)
    {
        switch (value)
        {
            case CssLength length:
                px = TransformContext.ToPx(length);
                return true;
            case CssNumber { Value: 0 }:
                px = 0;
                return true;
            case CssCalc calc when calc.TryLengthPercentage(out var components) && components.Percent == 0:
                px = components.Px;
                return true;
            case CssCalc calc when CssCalcResolver.Resolve(calc, CssResolutionContext.Default) is CssLength resolved:
                px = TransformContext.ToPx(resolved);
                return true;
            default:
                px = 0;
                return false;
        }
    }
}
