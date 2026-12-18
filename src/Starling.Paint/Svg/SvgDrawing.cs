// SPDX-License-Identifier: Apache-2.0
using System.Numerics;
using Starling.Common.Image;
using Starling.Css.Values;
using Starling.Layout;
using Starling.Paint.DisplayList;

namespace Starling.Paint.Svg;

/// <summary>Transforms map local paths to image device pixels. Clips and effects use device pixels.</summary>
public abstract record SvgDrawing
{
    private SvgDrawing() { }

    /// <summary>Overlap contributes a second winding to coverage before the brush is applied.</summary>
    public sealed record Paint(ClipShape Shape, Matrix2D Transform, SvgBrush Brush, ClipShape? Overlap) : SvgDrawing;

    public sealed record Image(ImageSource Source, Rect Bounds, Matrix2D Transform) : SvgDrawing;

    public sealed record Layer(IReadOnlyList<SvgDrawing> Children, float Opacity, BlendMode Blend,
        ClipShape? Clip, IReadOnlyList<SvgDrawing>? Mask, IReadOnlyList<SvgFilter> Filters) : SvgDrawing;
}

public abstract record SvgBrush
{
    private SvgBrush() { }

    public sealed record Solid(CssColor Color) : SvgBrush;

    /// <summary>Multiply the offset from Origin by Axis. Sum its components for linear, take its length for radial.</summary>
    public sealed record Gradient(Vector2 Origin, Vector2 Axis, CssGradient Ramp) : SvgBrush;

    public sealed record Pattern(int Width, int Height, IReadOnlyList<SvgDrawing> Children, float Opacity) : SvgBrush;
}

public abstract record SvgFilter
{
    private SvgFilter() { }

    public required string? Result { get; init; }

    public sealed record Blur(string? Input, float Sigma) : SvgFilter;
    public sealed record Offset(string? Input, float X, float Y) : SvgFilter;
    public sealed record Flood(Rect Bounds, CssColor Color) : SvgFilter;
    public sealed record Blend(string? Input, string? Backdrop, BlendMode Mode) : SvgFilter;
}
