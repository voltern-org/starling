// SPDX-License-Identifier: Apache-2.0
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using Starling.Common.Image;

namespace Starling.Paint;

public static class PngOutput
{
    /// <summary>Writes the rendered RGBA pixels as a PNG file.</summary>
    public static void SaveAsPng(this RenderedBitmap bitmap, string path)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        using var image = Image.WrapMemory<Rgba32>(bitmap.Rgba.AsMemory(), bitmap.Width, bitmap.Height);
        image.SaveAsPng(path);
    }

    /// <summary>Encodes the rendered RGBA pixels as PNG bytes.</summary>
    public static byte[] ToPng(this RenderedBitmap bitmap)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        using var image = Image.WrapMemory<Rgba32>(bitmap.Rgba.AsMemory(), bitmap.Width, bitmap.Height);
        using var png = new MemoryStream();
        image.SaveAsPng(png);
        return png.ToArray();
    }
}
