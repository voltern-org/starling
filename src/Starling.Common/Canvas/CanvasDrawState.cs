// SPDX-License-Identifier: Apache-2.0
namespace Starling.Common.Canvas;

/// <summary>The Porter-Duff operators and blend modes of
/// <c>globalCompositeOperation</c>. Numeric values also identify the operation to the Blood compositor.</summary>
public enum CanvasCompositeOperation
{
    SourceOver,
    SourceIn,
    SourceOut,
    SourceAtop,
    DestinationOver,
    DestinationIn,
    DestinationOut,
    DestinationAtop,
    Lighter,
    Copy,
    Xor,
    Multiply,
    Screen,
    Overlay,
    Darken,
    Lighten,
    ColorDodge,
    ColorBurn,
    HardLight,
    SoftLight,
    Difference,
    Exclusion,
    Hue,
    Saturation,
    Color,
    Luminosity,
    Clear,
}

public enum CanvasLineCap
{
    Butt,
    Round,
    Square,
}

public enum CanvasLineJoin
{
    Round,
    Bevel,
    Miter,
}

/// <summary>How a resampled image is filtered.</summary>
public enum CanvasImageFilter
{
    /// <summary>Nearest-neighbor sampling: <c>imageSmoothingEnabled</c> is false.</summary>
    Nearest,

    /// <summary>Bilinear sampling.</summary>
    Smooth,
}

/// <summary>
/// The line styles of a stroke, in user-space units. The dash list has an
/// even length, holds finite non-negative values and does not sum to zero.
/// </summary>
public sealed record CanvasStrokeStyle(double LineWidth, CanvasLineCap LineCap, CanvasLineJoin LineJoin, double MiterLimit)
{
    public IReadOnlyList<double> Dash { get; init; } = [];

    public double DashOffset { get; init; }
}

/// <summary>A drop shadow. The offsets and blur are in device pixels and the
/// current transform does not apply to them.</summary>
public sealed record CanvasShadow(CanvasColor Color, double OffsetX, double OffsetY, double Blur);

/// <summary>A rasterizer's resolved filter chain and the exact string assigned by script.</summary>
public abstract record CanvasFilter(string Text);

/// <summary>
/// A clipping region as per-pixel coverage over the whole bitmap, row by row.
/// 255 keeps a pixel and 0 masks it.
/// </summary>
public sealed class CanvasClip
{
    public CanvasClip(int width, int height, byte[] coverage)
    {
        ArgumentNullException.ThrowIfNull(coverage);
        ArgumentOutOfRangeException.ThrowIfNegative(width);
        ArgumentOutOfRangeException.ThrowIfNegative(height);
        if (coverage.Length != (long)width * height)
        {
            throw new ArgumentException("The coverage must hold one byte per pixel.", nameof(coverage));
        }

        Width = width;
        Height = height;
        Coverage = coverage;
    }

    public int Width { get; }

    public int Height { get; }

    public ReadOnlyMemory<byte> Coverage { get; }
}

/// <summary>
/// The state a drawing operation reads. <see cref="Transform"/> maps user space
/// to device pixels. <see cref="GlobalAlpha"/> is in 0..1. A null
/// <see cref="Shadow"/> draws no shadow and a null <see cref="Clip"/> does not clip.
/// </summary>
public sealed record CanvasDrawState(CanvasMatrix Transform, double GlobalAlpha, CanvasCompositeOperation Composite)
{
    public CanvasFilter? Filter { get; init; }

    public CanvasShadow? Shadow { get; init; }

    public CanvasClip? Clip { get; init; }

    public CanvasImageFilter ImageFilter { get; init; } = CanvasImageFilter.Smooth;
}
