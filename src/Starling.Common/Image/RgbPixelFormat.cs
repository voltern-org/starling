// SPDX-License-Identifier: Apache-2.0
namespace Starling.Common.Image;

/// <summary>The primary colors, transfer function and storage of straight
/// RGBA pixels. The default format is 8-bit sRGB.</summary>
public readonly record struct RgbPixelFormat(bool DisplayP3, bool Linear, bool Float16)
{
    public int BytesPerPixel => Float16 ? 8 : 4;

    /// <summary>The bytes per pixel for both the source and its 8-bit sRGB presentation.</summary>
    public int SnapshotBytesPerPixel => this == default ? 4 : BytesPerPixel + 4;
}
