using Starling.Common.Image;
using Starling.Paint;

namespace Starling.Engine.Tests;

internal static class PngComparison
{
    public static double Ssim(string actualPng, string goldenPng)
    {
        using var actual = Load(actualPng);
        using var golden = Load(goldenPng);
        if (actual.Width != golden.Width || actual.Height != golden.Height)
        {
            throw new InvalidOperationException(
                $"SSIM dimension mismatch: actual {actual.Width}x{actual.Height} vs golden {golden.Width}x{golden.Height}.");
        }

        return Starling.Common.Image.Ssim.ComputeRgba(actual.Rgba, golden.Rgba, actual.Width, actual.Height);
    }

    public static bool BytesEqual(string a, string b)
    {
        var ba = File.ReadAllBytes(a);
        var bb = File.ReadAllBytes(b);
        return ba.AsSpan().SequenceEqual(bb);
    }

    public static RenderedBitmap Load(string path)
    {
        using var image = RasterImageDecoder.Decode(File.ReadAllBytes(path));
        return new RenderedBitmap(image.Width, image.Height, image.Pixels.ToArray());
    }

    public static void WriteSolid(string path, int width, int height, (byte R, byte G, byte B, byte A) color)
    {
        var pixels = new byte[checked(width * height * 4)];
        for (var i = 0; i < pixels.Length; i += 4)
        {
            (pixels[i], pixels[i + 1], pixels[i + 2], pixels[i + 3]) = color;
        }

        using var bitmap = new RenderedBitmap(width, height, pixels);
        bitmap.SaveAsPng(path);
    }

    public static int CountExact(RenderedBitmap image, (byte R, byte G, byte B, byte A) color)
    {
        var count = 0;
        for (var y = 0; y < image.Height; y++)
        {
            for (var x = 0; x < image.Width; x++)
            {
                if (image.GetPixel(x, y) == color)
                {
                    count++;
                }
            }
        }
        return count;
    }
}
