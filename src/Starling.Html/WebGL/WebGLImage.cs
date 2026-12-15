// SPDX-License-Identifier: Apache-2.0
namespace Starling.Html.WebGL;

/// <summary>
/// One image of a texture level, a renderbuffer or the drawing buffer. Color
/// is RGBA8 with row 0 at the bottom, as OpenGL ES addresses it; a format
/// without some channels stores their fixed values, such as alpha 255 for RGB.
/// </summary>
internal sealed class WebGLImage
{
    private WebGLImage(int width, int height, int format, int type)
    {
        Width = width;
        Height = height;
        Format = format;
        Type = type;
    }

    public int Width { get; }

    public int Height { get; }

    /// <summary>The GL format: ALPHA, RGB, RGBA, LUMINANCE, LUMINANCE_ALPHA or a
    /// renderbuffer format.</summary>
    public int Format { get; }

    /// <summary>The pixel type it was specified with, or 0 for a renderbuffer.</summary>
    public int Type { get; }

    public byte[]? Color { get; private init; }

    /// <summary>The page pixel budget's charge for this image, released when it is replaced or deleted.</summary>
    public Starling.Common.Image.PixelLease? Lease { get; set; }

    public float[]? Depth { get; private init; }

    public byte[]? Stencil { get; private init; }

    /// <summary>True when the format stores alpha, so blending and writes change it.</summary>
    public bool HasAlpha => Format is GL.RGBA or GL.ALPHA or GL.LUMINANCE_ALPHA or GL.RGBA4 or GL.RGB5_A1;

    public static long BytesFor(int width, int height, bool color, bool depth, bool stencil) =>
        (long)width * height * ((color ? 4 : 0) + (depth ? 4 : 0) + (stencil ? 1 : 0));

    public static WebGLImage ForDrawingBuffer(int width, int height, bool alpha, bool depth, bool stencil)
    {
        var image = new WebGLImage(width, height, alpha ? GL.RGBA : GL.RGB, GL.UNSIGNED_BYTE)
        {
            Color = new byte[width * height * 4],
            Depth = depth ? new float[width * height] : null,
            Stencil = stencil ? new byte[width * height] : null,
        };
        image.Depth?.AsSpan().Fill(1);
        if (!alpha)
        {
            image.FillAlpha();
        }

        return image;
    }

    public static WebGLImage ForTexture(int width, int height, int format, int type)
    {
        var image = new WebGLImage(width, height, format, type) { Color = new byte[width * height * 4] };
        if (format is GL.RGB or GL.LUMINANCE)
        {
            image.FillAlpha();
        }

        return image;
    }

    public static WebGLImage ForRenderbuffer(int width, int height, int format) => format switch
    {
        GL.DEPTH_COMPONENT16 => new WebGLImage(width, height, format, 0) { Depth = new float[width * height] },
        GL.STENCIL_INDEX8 => new WebGLImage(width, height, format, 0) { Stencil = new byte[width * height] },
        GL.DEPTH_STENCIL => new WebGLImage(width, height, format, 0) { Depth = new float[width * height], Stencil = new byte[width * height] },
        _ => ForTexture(width, height, format, 0) is var color && format == GL.RGB565 ? color.WithAlpha() : color,
    };

    public static int BytesPerPixel(int format) => format switch
    {
        GL.DEPTH_COMPONENT16 or GL.RGBA4 or GL.RGB565 or GL.RGB5_A1 => 2,
        GL.STENCIL_INDEX8 => 1,
        GL.DEPTH_STENCIL => 4,
        _ => 4,
    };

    private WebGLImage WithAlpha()
    {
        FillAlpha();
        return this;
    }

    private void FillAlpha()
    {
        var color = Color!;
        for (var i = 3; i < color.Length; i += 4)
        {
            color[i] = 255;
        }
    }
}
