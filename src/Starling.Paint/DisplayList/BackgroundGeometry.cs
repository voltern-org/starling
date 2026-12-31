// SPDX-License-Identifier: Apache-2.0
using Starling.Common.Image;
using Starling.Css.Values;
using Starling.Layout;

namespace Starling.Paint.DisplayList;

/// <summary>
/// The size, position and tiling of one background layer inside its
/// positioning area (CSS Backgrounds 3 §3.6–§3.9).
/// </summary>
internal static class BackgroundGeometry
{
    /// <summary>
    /// The tiles of <paramref name="layer"/> in <paramref name="area"/>, the
    /// positioning area in page CSS px. Returns null when the tile has no area.
    /// </summary>
    public static BackgroundTiling? Tile(BackgroundLayer layer, Rect area, NaturalSize natural)
    {
        var (width, height) = Size(layer.Size, layer.Repeat, area.Width, area.Height, natural);
        if (!(width > 0) || !(height > 0) || double.IsInfinity(width) || double.IsInfinity(height))
        {
            return null;
        }

        var x = area.X + layer.Position.X.Resolve(area.Width, width);
        var y = area.Y + layer.Position.Y.Resolve(area.Height, height);
        return new BackgroundTiling(
            Axis(layer.Repeat.X, x, width, area.X, area.Width),
            Axis(layer.Repeat.Y, y, height, area.Y, area.Height));
    }

    /// <summary>
    /// [Spec] CSS Backgrounds 3 §3.9: the used tile size, including the
    /// <c>round</c> adjustment that fits a whole number of tiles.
    /// </summary>
    public static (double Width, double Height) Size(BackgroundSize size, BackgroundRepeat repeat, double areaWidth, double areaHeight, NaturalSize natural)
    {
        var ratio = natural.Ratio;
        double width, height;
        var widthAuto = false;
        var heightAuto = false;
        switch (size)
        {
            case BackgroundSize.Cover or BackgroundSize.Contain:
                (width, height) = ratio is { } fitRatio
                    ? Fit(fitRatio, areaWidth, areaHeight, cover: size is BackgroundSize.Cover)
                    : (areaWidth, areaHeight);
                break;

            case BackgroundSize.Explicit(var w, var h):
                widthAuto = w.IsAuto;
                heightAuto = h.IsAuto;
                double? specifiedWidth = w.Length is { } x ? Math.Max(0, x.Resolve(areaWidth)) : null;
                double? specifiedHeight = h.Length is { } y ? Math.Max(0, y.Resolve(areaHeight)) : null;
                (width, height) = (specifiedWidth, specifiedHeight) switch
                {
                    ({ } sw, { } sh) => (sw, sh),
                    ({ } sw, null) => (sw, ratio is { } r ? sw / r : natural.Height ?? areaHeight),
                    (null, { } sh) => (ratio is { } r ? sh * r : natural.Width ?? areaWidth, sh),
                    _ => DefaultSize(natural, areaWidth, areaHeight),
                };
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(size), size, null);
        }

        var roundX = repeat.X == BackgroundRepeatStyle.Round && width > 0 && areaWidth > 0;
        var roundY = repeat.Y == BackgroundRepeatStyle.Round && height > 0 && areaHeight > 0;
        var roundedWidth = roundX ? areaWidth / Math.Max(1, Math.Round(areaWidth / width)) : width;
        var roundedHeight = roundY ? areaHeight / Math.Max(1, Math.Round(areaHeight / height)) : height;

        // A round axis rescales an auto other axis to keep the aspect ratio.
        if (roundX && !roundY && heightAuto)
        {
            roundedHeight = height * roundedWidth / width;
        }
        else if (roundY && !roundX && widthAuto)
        {
            roundedWidth = width * roundedHeight / height;
        }

        return (roundedWidth, roundedHeight);
    }

    // [Spec] CSS Images 3 §5.3: the default sizing algorithm, with the
    // positioning area as the default object size.
    public static (double Width, double Height) DefaultSize(NaturalSize natural, double areaWidth, double areaHeight)
        => (natural.Width, natural.Height, natural.Ratio) switch
        {
            ({ } w, { } h, _) => (w, h),
            ({ } w, null, { } r) => (w, w / r),
            (null, { } h, { } r) => (h * r, h),
            ({ } w, null, null) => (w, areaHeight),
            (null, { } h, null) => (areaWidth, h),
            (null, null, { } r) => Fit(r, areaWidth, areaHeight, cover: false),
            _ => (areaWidth, areaHeight),
        };

    // The largest (contain) or smallest (cover) box of the ratio that fits
    // inside or covers the area.
    private static (double Width, double Height) Fit(double ratio, double areaWidth, double areaHeight, bool cover)
    {
        var width = cover ? Math.Max(areaWidth, areaHeight * ratio) : Math.Min(areaWidth, areaHeight * ratio);
        return (width, width / ratio);
    }

    // [Spec] CSS Backgrounds 3 §3.5: space places whole tiles with the first
    // and last touching the area edges; with room for fewer than two it
    // places one tile at the position.
    private static BackgroundTileAxis Axis(BackgroundRepeatStyle style, double position, double size, double areaStart, double areaLength)
    {
        switch (style)
        {
            case BackgroundRepeatStyle.Repeat or BackgroundRepeatStyle.Round:
                return new BackgroundTileAxis(position, size, size, repeats: true);
            case BackgroundRepeatStyle.Space:
                var count = Math.Floor((areaLength / size) + 1e-9);
                if (count < 2)
                {
                    return BackgroundTileAxis.Single(position, size);
                }

                var gap = (areaLength - (count * size)) / (count - 1);
                return new BackgroundTileAxis(areaStart, size, size + gap, repeats: true);
            default:
                return BackgroundTileAxis.Single(position, size);
        }
    }
}
