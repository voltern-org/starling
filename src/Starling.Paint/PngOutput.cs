// SPDX-License-Identifier: Apache-2.0
using Starling.Common.Image;
using Starling.Paint.Vello;

namespace Starling.Paint;

public static class PngOutput
{
    /// <summary>Writes the rendered RGBA pixels as a PNG file.</summary>
    public static void SaveAsPng(this RenderedBitmap bitmap, string path) => File.WriteAllBytes(path, bitmap.ToPng());

    /// <summary>Encodes the rendered RGBA pixels as PNG bytes.</summary>
    public static byte[] ToPng(this RenderedBitmap bitmap)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        return RasterImageEncoder.Encode(bitmap.Rgba, bitmap.Width, bitmap.Height, CodecFormat.Png, 0);
    }
}
