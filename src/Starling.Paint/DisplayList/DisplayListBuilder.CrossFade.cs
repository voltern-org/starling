// SPDX-License-Identifier: Apache-2.0
using Starling.Common.Image;
using Starling.Css.Values;
using Starling.Layout.Tree;

namespace Starling.Paint.DisplayList;

public sealed partial class DisplayListBuilder
{
    private static (BackgroundTileImage Image, NaturalSize Natural) ResolveCrossFade(
        BackgroundImage.CrossFade fade, IImageResolver? images, CssColor currentColor, double defaultWidth, double defaultHeight,
        ImageRendering rendering)
    {
        var count = fade.Parts.Count;
        var tiles = new BackgroundTileImage.Part[count];
        Span<double> sizes = count <= 16 ? stackalloc double[count * 3] : new double[checked(count * 3)];
        for (var i = 0; i < count; i++)
        {
            var part = fade.Parts[i];
            var tile = ResolveTileImage(part.Image, images, currentColor, defaultWidth, defaultHeight, rendering);
            tiles[i] = new BackgroundTileImage.Part(tile?.Image ?? new BackgroundTileImage.Solid(CssColor.Transparent), part.Weight);

            // CSS Images 4 §2.6.2. A source without natural dimensions
            // participates in the colors but does not affect the size.
            var natural = tile?.Natural ?? default;
            var width = double.NaN;
            var height = double.NaN;
            if (natural != default)
            {
                (width, height) = natural.Concrete(defaultWidth, defaultHeight);
            }
            sizes[i * 3] = part.Weight;
            sizes[i * 3 + 1] = width;
            sizes[i * 3 + 2] = height;
        }
        return (new BackgroundTileImage.CrossFade(tiles), CssBackground.CrossFadeSize(sizes));
    }
}
