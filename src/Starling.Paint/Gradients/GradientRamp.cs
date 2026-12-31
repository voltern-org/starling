// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Values;

namespace Starling.Paint.Gradients;

/// <summary>
/// Resolved gradient geometry and one row of premultiplied sRGB samples.
/// The first and last texels hold the colors outside the stop interval.
/// </summary>
public sealed record GradientRamp(
    (double X, double Y) Origin,
    (double X, double Y) Axis,
    double FromTurns,
    double First,
    double Span,
    byte[] Rgba)
{
    /// <summary>Returns null for an empty CSS pixel box or a gradient without color stops.</summary>
    public static GradientRamp? Create(CssGradient gradient, double width, double height, double deviceScale)
        => GradientShader.Create(gradient, width, height, deviceScale)?.ExportRamp();
}
