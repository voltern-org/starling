// SPDX-License-Identifier: Apache-2.0
using System.Runtime.InteropServices;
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
        return new BitmapView(bitmap.Width, bitmap.Height, bitmap.Rgba).ToPng();
    }

    /// <summary>Reads the leased pixels synchronously without retaining them.</summary>
    public static byte[] ToPng(this BitmapView view)
    {
        using var image = Image.WrapMemory<Rgba32>(MemoryMarshal.AsMemory(view.Rgba), view.Width, view.Height);
        using var png = new MemoryStream();
        image.SaveAsPng(png);
        return png.ToArray();
    }
}
