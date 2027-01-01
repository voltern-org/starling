// SPDX-License-Identifier: Apache-2.0
using System.Numerics;
using Starling.Css.Parser;
using Starling.Css.Svg;
using Starling.Css.Transforms;
using Starling.Css.Values;

namespace Starling.Paint.Svg;

/// <summary>
/// CSS Transforms 1 §7 for SVG elements: the <c>transform</c> attribute and
/// the CSS <c>transform</c> property both become a <see cref="TransformMatrix"/>
/// about <c>transform-origin</c> within the <c>transform-box</c>.
/// </summary>
internal static class SvgElementTransform
{
    /// <summary>
    /// The <c>transform</c> attribute in the SVG transform-list grammar that
    /// the SVG DOM parses. An invalid list is in error and applies no transform.
    /// </summary>
    public static TransformMatrix ParseAttribute(string? text)
    {
        var matrix = TransformMatrix.Identity;
        if (SvgTransformList.ParseTransformList(text) is not { } list)
        {
            return matrix;
        }

        foreach (var function in list)
        {
            matrix = matrix.Multiply(TransformMatrix.FromAffine(function.A, function.B, function.C, function.D, function.E, function.F));
        }

        return matrix;
    }

    /// <summary>A CSS declaration value, or null when the text is absent.</summary>
    public static CssValue? ParseValue(string? text)
        => string.IsNullOrWhiteSpace(text) ? null : CssValueParser.Parse(new CssParser(text).ParseComponentValueList());

    /// <summary>A valid <c>transform-origin</c> value, or null when the text is
    /// absent or does not match the CSS Transforms position grammar.</summary>
    public static CssValue? ParseOrigin(string? text)
    {
        var value = ParseValue(text);
        if (value is null)
        {
            return null;
        }

        if (value is not CssValueList list)
        {
            return IsOriginComponent(value) ? value : null;
        }

        var items = list.Values;
        if (items.Count is < 1 or > 3)
        {
            return null;
        }

        if (items.Count == 1)
        {
            return IsOriginComponent(items[0]) ? value : null;
        }

        if (items.Count == 3 && !IsOriginLength(items[2]))
        {
            return null;
        }

        var first = items[0];
        var second = items[1];
        var horizontalFirst = IsHorizontalKeyword(first) || IsLengthPercentage(first);
        var verticalFirst = IsVerticalKeyword(first);
        var horizontalSecond = IsHorizontalKeyword(second);
        var verticalSecond = IsVerticalKeyword(second) || IsLengthPercentage(second);
        return horizontalFirst && verticalSecond || verticalFirst && horizontalSecond ? value : null;

        static bool IsOriginComponent(CssValue candidate)
            => IsHorizontalKeyword(candidate) || IsVerticalKeyword(candidate) || IsLengthPercentage(candidate);

        static bool IsLengthPercentage(CssValue candidate)
            => candidate is CssLength or CssPercentage or CssNumber or CssCalc;

        static bool IsOriginLength(CssValue candidate)
            => candidate is CssLength or CssNumber or CssCalc;

        static bool IsHorizontalKeyword(CssValue candidate)
            => candidate is CssKeyword { Name: "left" or "center" or "right" };

        static bool IsVerticalKeyword(CssValue candidate)
            => candidate is CssKeyword { Name: "top" or "center" or "bottom" };
    }

    /// <summary>Flattens <paramref name="matrix"/> onto the z = 0 plane as a
    /// row-vector matrix for the rasterizer.</summary>
    public static Matrix3x2 ToRaster(in TransformMatrix matrix)
    {
        var affine = matrix.ToAffineOnPlane();
        return new Matrix3x2((float)affine.A, (float)affine.B, (float)affine.C, (float)affine.D, (float)affine.E, (float)affine.F);
    }

    /// <summary>
    /// <paramref name="local"/> applied about the origin at
    /// (<paramref name="originX"/>, <paramref name="originY"/>), as a
    /// row-vector matrix for the rasterizer. A 3D matrix flattens onto the plane.
    /// </summary>
    public static Matrix3x2 About(in TransformMatrix local, double originX, double originY)
        => ToRaster(local.About(originX, originY));
}
