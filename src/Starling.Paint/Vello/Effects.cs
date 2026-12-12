// SPDX-License-Identifier: Apache-2.0
using System.Numerics;
using Starling.Paint.Compositing;

namespace Starling.Paint.Vello;

internal sealed partial class RasterSurface
{
    public void GaussianBlur(float sigma) => LayerBlur.Blur(this, sigma, BlurEdge.Clamp);

    public void Brightness(float amount) => ApplyColorMatrix(Matrix4x4.CreateScale(amount), 0);

    public void Contrast(float amount) => ApplyColorMatrix(Matrix4x4.CreateScale(amount), (1 - amount) / 2);

    public void Invert(float amount) => ApplyColorMatrix(Matrix4x4.CreateScale(1 - (2 * amount)), amount);

    public void Opacity(float amount) => ApplyColorMatrix(Matrix4x4.Identity with { M44 = amount }, 0);

    // Filter Effects Level 1 uses different luminance coefficients for
    // grayscale and feColorMatrix saturation. Vector4.Transform uses row vectors.
    public void Grayscale(float amount)
    {
        var gray = new Matrix4x4(
            .2126f, .2126f, .2126f, 0,
            .7152f, .7152f, .7152f, 0,
            .0722f, .0722f, .0722f, 0,
            0, 0, 0, 1);
        ApplyColorMatrix(Matrix4x4.Lerp(Matrix4x4.Identity, gray, amount), 0);
    }

    public void Sepia(float amount)
    {
        var sepia = new Matrix4x4(
            .393f, .349f, .272f, 0,
            .769f, .686f, .534f, 0,
            .189f, .168f, .131f, 0,
            0, 0, 0, 1);
        ApplyColorMatrix(Matrix4x4.Lerp(Matrix4x4.Identity, sepia, amount), 0);
    }

    private static readonly Matrix4x4 Luminance = new(
        .213f, .213f, .213f, 0,
        .715f, .715f, .715f, 0,
        .072f, .072f, .072f, 0,
        0, 0, 0, 1);

    public void Saturate(float amount) => ApplyColorMatrix(Matrix4x4.Lerp(Luminance, Matrix4x4.Identity, amount), 0);

    public void Hue(float degrees)
    {
        var (sin, cos) = MathF.SinCos(float.DegreesToRadians(degrees % 360));
        var rotation = new Matrix4x4(
            -.213f, .143f, -.787f, 0,
            -.715f, .140f, .715f, 0,
            .928f, -.283f, .072f, 0,
            0, 0, 0, 0);
        ApplyColorMatrix(Matrix4x4.Lerp(Luminance, Matrix4x4.Identity, cos) + (rotation * sin), 0);
    }

    private void ApplyColorMatrix(Matrix4x4 matrix, float rgbOffset)
    {
        var offset = new Vector4(rgbOffset, rgbOffset, rgbOffset, 0);
        for (var y = 0; y < Height; y++)
        {
            foreach (ref var pixel in Row(y))
            {
                var color = Vector4.Transform(pixel.ToScaledVector4(), matrix) + offset;
                pixel = Rgba32.FromScaledVector4(color);
            }
        }
    }
}
