// SPDX-License-Identifier: Apache-2.0
using System.Buffers.Binary;
using System.Numerics;
using Starling.Common.Image;
using Starling.Dom;

namespace Starling.Html.WebGL;

/// <summary>The kind of an <c>ArrayBufferView</c> that WebGL checks pixel
/// arguments against.</summary>
public enum WebGLArrayKind
{
    Unknown,
    Int8,
    Uint8,
    Uint8Clamped,
    Int16,
    Uint16,
    Int32,
    Uint32,
    Float32,
    Other,
}

public sealed partial class WebGLRenderingContext
{
    private static readonly int[] CubeFaces =
    [
        GL.TEXTURE_CUBE_MAP_POSITIVE_X, GL.TEXTURE_CUBE_MAP_NEGATIVE_X, GL.TEXTURE_CUBE_MAP_POSITIVE_Y,
        GL.TEXTURE_CUBE_MAP_NEGATIVE_Y, GL.TEXTURE_CUBE_MAP_POSITIVE_Z, GL.TEXTURE_CUBE_MAP_NEGATIVE_Z,
    ];

    private static readonly int MaxLevel = BitOperations.Log2(MaxSize);

    public WebGLTexture CreateTexture() => new(this);

    public void BindTexture(int target, WebGLTexture? texture)
    {
        if (!Live(texture))
        {
            return;
        }

        if (target is not (GL.TEXTURE_2D or GL.TEXTURE_CUBE_MAP))
        {
            Error(GL.INVALID_ENUM);
            return;
        }

        if (texture is not null)
        {
            if (texture.Target != 0 && texture.Target != target)
            {
                Error(GL.INVALID_OPERATION);
                return;
            }

            if (texture.Target == 0)
            {
                texture.Target = target;
                texture.Faces = target == GL.TEXTURE_2D ? [new WebGLImage?[MaxLevel + 1]] : Enumerable.Range(0, 6).Select(static _ => new WebGLImage?[MaxLevel + 1]).ToArray();
            }
        }

        (target == GL.TEXTURE_2D ? _textures2D : _texturesCube)[_activeTexture] = texture;
    }

    public void DeleteTexture(WebGLTexture? texture)
    {
        if (!Owns(texture) || texture is null || texture.Deleted)
        {
            return;
        }

        texture.Deleted = true;
        for (var i = 0; i < _textures2D.Length; i++)
        {
            if (_textures2D[i] == texture)
            {
                _textures2D[i] = null;
            }

            if (_texturesCube[i] == texture)
            {
                _texturesCube[i] = null;
            }
        }

        Detach(texture);
        foreach (var image in texture.Faces.SelectMany(static f => f))
        {
            image?.Lease?.Release();
        }
    }

    public bool IsTexture(WebGLTexture? texture) => texture is { Deleted: false, Target: not 0 } && IsCurrent(texture);

    // The texture bound to the active unit for a TEXTURE_2D or cube map face target.
    private WebGLTexture? TextureFor(int target, out int face)
    {
        face = 0;
        WebGLTexture? texture;
        if (target == GL.TEXTURE_2D)
        {
            texture = _textures2D[_activeTexture];
        }
        else if (Array.IndexOf(CubeFaces, target) is >= 0 and var index)
        {
            face = index;
            texture = _texturesCube[_activeTexture];
        }
        else
        {
            Error(GL.INVALID_ENUM);
            return null;
        }

        if (texture is null)
        {
            Error(GL.INVALID_OPERATION);
        }

        return texture;
    }

    private WebGLTexture? TextureForParameter(int target)
    {
        if (target is not (GL.TEXTURE_2D or GL.TEXTURE_CUBE_MAP))
        {
            Error(GL.INVALID_ENUM);
            return null;
        }

        var texture = (target == GL.TEXTURE_2D ? _textures2D : _texturesCube)[_activeTexture];
        if (texture is null)
        {
            Error(GL.INVALID_OPERATION);
        }

        return texture;
    }

    public void TexParameterf(int target, int pname, float param)
    {
        if (pname == GLExt.TEXTURE_MAX_ANISOTROPY_EXT && _anisotropic is not null)
        {
            SetMaxAnisotropy(target, param);
            return;
        }

        TexParameteri(target, pname, (int)param);
    }

    // EXT_texture_filter_anisotropic: the value keeps what the page set; the
    // sampler limits it to MAX_TEXTURE_MAX_ANISOTROPY_EXT.
    private void SetMaxAnisotropy(int target, float value)
    {
        if (TextureForParameter(target) is not { } texture)
        {
            return;
        }

        if (!(value >= 1))
        {
            Error(GL.INVALID_VALUE);
            return;
        }

        texture.MaxAnisotropy = value;
    }

    public void TexParameteri(int target, int pname, int param)
    {
        if (pname == GLExt.TEXTURE_MAX_ANISOTROPY_EXT && _anisotropic is not null)
        {
            SetMaxAnisotropy(target, param);
            return;
        }

        if (TextureForParameter(target) is not { } texture)
        {
            return;
        }

        var valid = pname switch
        {
            GL.TEXTURE_MIN_FILTER => param is GL.NEAREST or GL.LINEAR or GL.NEAREST_MIPMAP_NEAREST or GL.LINEAR_MIPMAP_NEAREST or GL.NEAREST_MIPMAP_LINEAR or GL.LINEAR_MIPMAP_LINEAR,
            GL.TEXTURE_MAG_FILTER => param is GL.NEAREST or GL.LINEAR,
            GL.TEXTURE_WRAP_S or GL.TEXTURE_WRAP_T => param is GL.REPEAT or GL.CLAMP_TO_EDGE or GL.MIRRORED_REPEAT,
            _ => false,
        };
        if (!valid)
        {
            Error(GL.INVALID_ENUM);
            return;
        }

        switch (pname)
        {
            case GL.TEXTURE_MIN_FILTER:
                texture.MinFilter = param;
                break;
            case GL.TEXTURE_MAG_FILTER:
                texture.MagFilter = param;
                break;
            case GL.TEXTURE_WRAP_S:
                texture.WrapS = param;
                break;
            default:
                texture.WrapT = param;
                break;
        }
    }

    public object? GetTexParameter(int target, int pname)
    {
        if (TextureForParameter(target) is not { } texture)
        {
            return null;
        }

        switch (pname)
        {
            case GL.TEXTURE_MIN_FILTER:
                return texture.MinFilter;
            case GL.TEXTURE_MAG_FILTER:
                return texture.MagFilter;
            case GL.TEXTURE_WRAP_S:
                return texture.WrapS;
            case GL.TEXTURE_WRAP_T:
                return texture.WrapT;
            case GLExt.TEXTURE_MAX_ANISOTROPY_EXT when _anisotropic is not null:
                return (double)texture.MaxAnisotropy;
            default:
                Error(GL.INVALID_ENUM);
                return null;
        }
    }

    private static int ChannelsOf(int format) => format switch
    {
        GL.RGBA or GLExt.SRGB_ALPHA_EXT => 4,
        GL.RGB or GLExt.SRGB_EXT => 3,
        GL.LUMINANCE_ALPHA => 2,
        GL.LUMINANCE or GL.ALPHA => 1,
        _ => 0,
    };

    // OpenGL ES 2.0 §3.7.1 with the WebGL 1.0 §5.14.8 checks. Gives the bytes
    // per pixel of the format and type, or 0 after recording an error.
    private int CheckImageSpecification(int target, int level, int internalformat, int width, int height, int border, int format, int type, out WebGLTexture? texture, out int face)
    {
        texture = TextureFor(target, out face);
        if (texture is null)
        {
            return 0;
        }

        var depth = IsDepthFormat(format);
        if ((ChannelsOf(format) == 0 && !depth) || !IsTextureType(type) || IsDisabledSrgb(format))
        {
            Error(GL.INVALID_ENUM);
            return 0;
        }

        if (level < 0 || level > MaxLevel || width < 0 || height < 0 || width > MaxSize >> level || height > MaxSize >> level || border != 0
            || (target != GL.TEXTURE_2D && width != height) || (ChannelsOf(internalformat) == 0 && !IsDepthFormat(internalformat)) || IsDisabledSrgb(internalformat))
        {
            Error(GL.INVALID_VALUE);
            return 0;
        }

        if (internalformat != format || (type == GL.UNSIGNED_SHORT_5_6_5 && format != GL.RGB)
            || (type is GL.UNSIGNED_SHORT_4_4_4_4 or GL.UNSIGNED_SHORT_5_5_5_1 && format != GL.RGBA)
            || depth != IsDepthType(type)
            || (IsSrgbFormat(format) && type != GL.UNSIGNED_BYTE)
            || (type == GLExt.UNSIGNED_INT_24_8_WEBGL) != (format == GL.DEPTH_STENCIL))
        {
            Error(GL.INVALID_OPERATION);
            return 0;
        }

        // WEBGL_depth_texture: a depth texture has one 2D level.
        if (depth && (target != GL.TEXTURE_2D || level != 0))
        {
            Error(GL.INVALID_OPERATION);
            return 0;
        }

        // OpenGL ES 2.0 §3.7.1: a level above 0 needs power-of-two sides.
        if (level > 0 && (!BitOperations.IsPow2(Math.Max(width, 1)) || !BitOperations.IsPow2(Math.Max(height, 1))))
        {
            Error(GL.INVALID_VALUE);
            return 0;
        }

        return BytesPerPixel(format, type);
    }

    // OES_texture_float adds FLOAT to the texel types, OES_texture_half_float
    // adds HALF_FLOAT_OES and WEBGL_depth_texture adds the depth types.
    private bool IsTextureType(int type) =>
        type is GL.UNSIGNED_BYTE or GL.UNSIGNED_SHORT_5_6_5 or GL.UNSIGNED_SHORT_4_4_4_4 or GL.UNSIGNED_SHORT_5_5_5_1
        || (type == GL.FLOAT && _textureFloat is not null)
        || (type == GLExt.HALF_FLOAT_OES && _textureHalfFloat is not null)
        || (IsDepthType(type) && _depthTexture is not null);

    // EXT_sRGB: SRGB_EXT and SRGB_ALPHA_EXT, stored with UNSIGNED_BYTE.
    private static bool IsSrgbFormat(int format) => format is GLExt.SRGB_EXT or GLExt.SRGB_ALPHA_EXT;

    private bool IsDisabledSrgb(int format) => IsSrgbFormat(format) && _srgb is null;

    private static bool IsDepthType(int type) => type is GL.UNSIGNED_SHORT or GL.UNSIGNED_INT or GLExt.UNSIGNED_INT_24_8_WEBGL;

    private bool IsDepthFormat(int format) => format is GL.DEPTH_COMPONENT or GL.DEPTH_STENCIL && _depthTexture is not null;

    private static int BytesPerPixel(int format, int type) => type switch
    {
        GL.UNSIGNED_BYTE => ChannelsOf(format),
        GL.FLOAT => ChannelsOf(format) * 4,
        GLExt.HALF_FLOAT_OES => ChannelsOf(format) * 2,
        GL.UNSIGNED_INT or GLExt.UNSIGNED_INT_24_8_WEBGL => 4,
        _ => 2,
    };

    private bool StoreImage(WebGLTexture texture, int face, int level, WebGLImage image)
    {
        if (!image.TryCharge(_host.Pixels))
        {
            Error(GL.OUT_OF_MEMORY);
            return false;
        }

        texture.Faces[face][level]?.Lease?.Release();
        texture.Faces[face][level] = image;
        return true;
    }

    /// <summary><c>texImage2D</c> with an <c>ArrayBufferView</c>, or with null
    /// pixels when <paramref name="pixels"/> is <see cref="WebGLArrayKind.Unknown"/>.</summary>
    public void TexImage2D(int target, int level, int internalformat, int width, int height, int border, int format, int type, ReadOnlySpan<byte> pixels, WebGLArrayKind kind)
    {
        var bytesPerPixel = CheckImageSpecification(target, level, internalformat, width, height, border, format, type, out var texture, out var face);
        if (bytesPerPixel == 0)
        {
            return;
        }

        // WEBGL_depth_texture: a depth texture starts empty.
        if (kind != WebGLArrayKind.Unknown && IsDepthFormat(format))
        {
            Error(GL.INVALID_OPERATION);
            return;
        }

        var image = WebGLImage.ForTexture(width, height, format, type);
        if (kind != WebGLArrayKind.Unknown && !Unpack(pixels, kind, width, height, format, type, bytesPerPixel, image, 0, 0))
        {
            return;
        }

        StoreImage(texture!, face, level, image);
    }

    public void TexSubImage2D(int target, int level, int xoffset, int yoffset, int width, int height, int format, int type, ReadOnlySpan<byte> pixels, WebGLArrayKind kind)
    {
        if (SubImageTarget(target, level, xoffset, yoffset, width, height, format, type) is not { } image)
        {
            return;
        }

        if (kind == WebGLArrayKind.Unknown)
        {
            Error(GL.INVALID_VALUE);
            return;
        }

        Unpack(pixels, kind, width, height, format, type, BytesPerPixel(format, type), image, xoffset, yoffset);
    }

    private WebGLImage? SubImageTarget(int target, int level, int xoffset, int yoffset, int width, int height, int format, int type)
    {
        if (TextureFor(target, out var face) is not { } texture)
        {
            return null;
        }

        // WEBGL_depth_texture: a depth texture takes no sub-image.
        if (IsDepthFormat(format))
        {
            Error(GL.INVALID_OPERATION);
            return null;
        }

        if (ChannelsOf(format) == 0 || !IsTextureType(type) || IsDisabledSrgb(format))
        {
            Error(GL.INVALID_ENUM);
            return null;
        }

        if (level < 0 || level > MaxLevel || width < 0 || height < 0 || xoffset < 0 || yoffset < 0)
        {
            Error(GL.INVALID_VALUE);
            return null;
        }

        if (texture.Faces[face][level] is not { } image)
        {
            Error(GL.INVALID_OPERATION);
            return null;
        }

        if (xoffset + width > image.Width || yoffset + height > image.Height)
        {
            Error(GL.INVALID_VALUE);
            return null;
        }

        // WebGL 1.0 §5.14.8: the format and type must match the image's.
        if (format != image.Format || type != image.Type)
        {
            Error(GL.INVALID_OPERATION);
            return null;
        }

        return image;
    }

    private bool Unpack(ReadOnlySpan<byte> source, WebGLArrayKind kind, int width, int height, int format, int type, int bytesPerPixel, WebGLImage image, int x0, int y0)
    {
        var expected = type switch
        {
            GL.UNSIGNED_BYTE => kind is WebGLArrayKind.Uint8 or WebGLArrayKind.Uint8Clamped,
            GL.FLOAT => kind == WebGLArrayKind.Float32,
            _ => kind == WebGLArrayKind.Uint16,
        };
        if (!expected)
        {
            Error(GL.INVALID_OPERATION);
            return false;
        }

        if (width == 0 || height == 0)
        {
            return true;
        }

        var rowBytes = width * bytesPerPixel;
        var stride = Align(rowBytes, Gl.UnpackAlignment);
        if ((long)stride * (height - 1) + rowBytes > source.Length)
        {
            Error(GL.INVALID_OPERATION);
            return false;
        }

        var targetWidth = image.Width;
        if (image.Floats is { } floats)
        {
            Span<float> texel = stackalloc float[4];
            for (var row = 0; row < height; row++)
            {
                var sourceRow = Gl.UnpackFlipY ? height - 1 - row : row;
                for (var x = 0; x < width; x++)
                {
                    DecodeFloat(source.Slice(sourceRow * stride + x * bytesPerPixel, bytesPerPixel), format, type, texel);
                    if (Gl.UnpackPremultiplyAlpha)
                    {
                        (texel[0], texel[1], texel[2]) = (texel[0] * texel[3], texel[1] * texel[3], texel[2] * texel[3]);
                    }

                    var at = ((y0 + row) * targetWidth + x0 + x) * 4;
                    for (var c = 0; c < 4; c++)
                    {
                        floats[at + c] = image.Store(texel[c]);
                    }
                }
            }

            return true;
        }

        var target = image.Color!;
        Span<byte> rgba = stackalloc byte[4];
        for (var row = 0; row < height; row++)
        {
            var sourceRow = Gl.UnpackFlipY ? height - 1 - row : row;
            for (var x = 0; x < width; x++)
            {
                Decode(source.Slice(sourceRow * stride + x * bytesPerPixel, bytesPerPixel), format, type, rgba);
                if (Gl.UnpackPremultiplyAlpha)
                {
                    Premultiply(rgba);
                }

                rgba.CopyTo(target.AsSpan(((y0 + row) * targetWidth + x0 + x) * 4));
            }
        }

        return true;
    }

    private static int Align(int value, int alignment) => (value + alignment - 1) / alignment * alignment;

    private static void Premultiply(Span<byte> rgba)
    {
        for (var c = 0; c < 3; c++)
        {
            rgba[c] = (byte)((rgba[c] * rgba[3] + 127) / 255);
        }
    }

    // One source pixel as the RGBA that sampling reads (OpenGL ES 2.0 table 3.12).
    private static void Decode(ReadOnlySpan<byte> pixel, int format, int type, Span<byte> rgba)
    {
        format = StorageFormat(format);
        if (type != GL.UNSIGNED_BYTE)
        {
            var v = pixel[0] | pixel[1] << 8;
            (rgba[0], rgba[1], rgba[2], rgba[3]) = type switch
            {
                GL.UNSIGNED_SHORT_5_6_5 => (Scale(v >> 11, 31), Scale(v >> 5 & 63, 63), Scale(v & 31, 31), (byte)255),
                GL.UNSIGNED_SHORT_4_4_4_4 => (Scale(v >> 12, 15), Scale(v >> 8 & 15, 15), Scale(v >> 4 & 15, 15), Scale(v & 15, 15)),
                _ => (Scale(v >> 11, 31), Scale(v >> 6 & 31, 31), Scale(v >> 1 & 31, 31), (byte)((v & 1) * 255)),
            };
            return;
        }

        (rgba[0], rgba[1], rgba[2], rgba[3]) = format switch
        {
            GL.RGBA => (pixel[0], pixel[1], pixel[2], pixel[3]),
            GL.RGB => (pixel[0], pixel[1], pixel[2], (byte)255),
            GL.LUMINANCE_ALPHA => (pixel[0], pixel[0], pixel[0], pixel[1]),
            GL.LUMINANCE => (pixel[0], pixel[0], pixel[0], (byte)255),
            _ => ((byte)0, (byte)0, (byte)0, pixel[0]),
        };
    }

    // One FLOAT or HALF_FLOAT_OES source pixel as the RGBA that sampling
    // reads (OpenGL ES 2.0 table 3.12).
    private static void DecodeFloat(ReadOnlySpan<byte> pixel, int format, int type, Span<float> rgba)
    {
        var size = type == GL.FLOAT ? 4 : 2;
        var first = ReadFloat(pixel, 0, size);
        (rgba[0], rgba[1], rgba[2], rgba[3]) = format switch
        {
            GL.RGBA => (first, ReadFloat(pixel, 1, size), ReadFloat(pixel, 2, size), ReadFloat(pixel, 3, size)),
            GL.RGB => (first, ReadFloat(pixel, 1, size), ReadFloat(pixel, 2, size), 1f),
            GL.LUMINANCE_ALPHA => (first, first, first, ReadFloat(pixel, 1, size)),
            GL.LUMINANCE => (first, first, first, 1f),
            _ => (0f, 0f, 0f, first),
        };
    }

    private static float ReadFloat(ReadOnlySpan<byte> pixel, int index, int size) => size == 4
        ? BinaryPrimitives.ReadSingleLittleEndian(pixel[(index * 4)..])
        : (float)BinaryPrimitives.ReadHalfLittleEndian(pixel[(index * 2)..]);

    private static byte Scale(int value, int max) => (byte)((value * 255 + max / 2) / max);

    // A straight-alpha RGBA color as the format and type store it.
    // EXT_sRGB: an sRGB image keeps its encoded bytes as RGB or RGBA does.
    private static int StorageFormat(int format) => format switch
    {
        GLExt.SRGB_EXT => GL.RGB,
        GLExt.SRGB_ALPHA_EXT => GL.RGBA,
        _ => format,
    };

    private static void Encode(Span<byte> rgba, int format, int type)
    {
        format = StorageFormat(format);
        (rgba[0], rgba[1], rgba[2], rgba[3]) = format switch
        {
            GL.RGB or GL.LUMINANCE => (rgba[0], format == GL.LUMINANCE ? rgba[0] : rgba[1], format == GL.LUMINANCE ? rgba[0] : rgba[2], (byte)255),
            GL.LUMINANCE_ALPHA => (rgba[0], rgba[0], rgba[0], rgba[3]),
            GL.ALPHA => ((byte)0, (byte)0, (byte)0, rgba[3]),
            _ => (rgba[0], rgba[1], rgba[2], rgba[3]),
        };
        var bits = type switch
        {
            GL.UNSIGNED_SHORT_5_6_5 => (5, 6, 5, 8),
            GL.UNSIGNED_SHORT_4_4_4_4 => (4, 4, 4, 4),
            GL.UNSIGNED_SHORT_5_5_5_1 => (5, 5, 5, 1),
            _ => (8, 8, 8, 8),
        };
        rgba[0] = Quantize(rgba[0], bits.Item1);
        rgba[1] = Quantize(rgba[1], bits.Item2);
        rgba[2] = Quantize(rgba[2], bits.Item3);
        rgba[3] = Quantize(rgba[3], bits.Item4);
    }

    private static byte Quantize(byte value, int bits)
    {
        if (bits == 8)
        {
            return value;
        }

        var max = (1 << bits) - 1;
        return Scale((value * max + 127) / 255, max);
    }

    /// <summary>
    /// <c>texImage2D</c> with a DOM source: an image, a canvas, an
    /// <c>ImageBitmap</c>, image data or an <c>OffscreenCanvas</c>, given as
    /// its straight-alpha pixels. Throws <c>SecurityError</c> for pixels from
    /// another origin (WebGL 1.0 §4.2).
    /// </summary>
    public void TexImage2D(int target, int level, int internalformat, int format, int type, DecodedImage? source, bool originClean)
    {
        if (!originClean)
        {
            throw DomException.Create("SecurityError", "The image holds content from another origin.");
        }

        var (width, height) = (source?.Width ?? 0, source?.Height ?? 0);
        if (CheckImageSpecification(target, level, internalformat, width, height, 0, format, type, out var texture, out var face) == 0)
        {
            return;
        }

        if (IsDepthFormat(format))
        {
            Error(GL.INVALID_OPERATION);
            return;
        }

        var image = WebGLImage.ForTexture(width, height, format, type);
        if (source is not null)
        {
            CopyFrom(source, image, 0, 0, format, type);
        }

        StoreImage(texture!, face, level, image);
    }

    public void TexSubImage2D(int target, int level, int xoffset, int yoffset, int format, int type, DecodedImage? source, bool originClean)
    {
        if (!originClean)
        {
            throw DomException.Create("SecurityError", "The image holds content from another origin.");
        }

        var (width, height) = (source?.Width ?? 0, source?.Height ?? 0);
        if (SubImageTarget(target, level, xoffset, yoffset, width, height, format, type) is { } image && source is not null)
        {
            CopyFrom(source, image, xoffset, yoffset, format, type);
        }
    }

    // WebGL 1.0 §5.14.8: the first source row is the top of a DOM image,
    // unless UNPACK_FLIP_Y_WEBGL is set.
    private void CopyFrom(DecodedImage source, WebGLImage image, int x0, int y0, int format, int type)
    {
        var targetWidth = image.Width;
        using var reader = source.BorrowPixels();
        var pixels = reader.Pixels.Span;
        Span<byte> rgba = stackalloc byte[4];
        for (var row = 0; row < source.Height; row++)
        {
            var sourceRow = Gl.UnpackFlipY ? source.Height - 1 - row : row;
            for (var x = 0; x < source.Width; x++)
            {
                pixels.Slice((sourceRow * source.Width + x) * 4, 4).CopyTo(rgba);
                if (Gl.UnpackPremultiplyAlpha)
                {
                    Premultiply(rgba);
                }

                var at = ((y0 + row) * targetWidth + x0 + x) * 4;
                if (image.Floats is { } floats)
                {
                    Encode(rgba, format, GL.UNSIGNED_BYTE);
                    for (var c = 0; c < 4; c++)
                    {
                        floats[at + c] = image.Store(rgba[c] / 255f);
                    }
                }
                else
                {
                    Encode(rgba, format, type);
                    rgba.CopyTo(image.Color.AsSpan(at));
                }
            }
        }
    }

    // WEBGL_compressed_texture_s3tc and WEBGL_compressed_texture_s3tc_srgb
    // add the S3TC formats; without them no format is compressed.
    private bool IsEnabledCompressedFormat(int format) =>
        (S3tc.IsLinearFormat(format) && _s3tc is not null) || (S3tc.IsSrgbFormat(format) && _s3tcSrgb is not null);

    private uint[] CompressedFormats()
    {
        var formats = new List<uint>();
        if (_s3tc is not null)
        {
            formats.AddRange([S3tc.RgbDxt1, S3tc.RgbaDxt1, S3tc.RgbaDxt3, S3tc.RgbaDxt5]);
        }

        if (_s3tcSrgb is not null)
        {
            formats.AddRange([S3tc.SrgbDxt1, S3tc.SrgbAlphaDxt1, S3tc.SrgbAlphaDxt3, S3tc.SrgbAlphaDxt5]);
        }

        return [.. formats];
    }

    /// <summary>
    /// <c>compressedTexImage2D</c>: decodes the S3TC blocks of
    /// <paramref name="data"/> into the level, after the size checks of the
    /// format's extension. Pixel storage parameters do not apply.
    /// </summary>
    public void CompressedTexImage2D(int target, int level, int internalformat, int width, int height, int border, ReadOnlySpan<byte> data)
    {
        if (TextureFor(target, out var face) is not { } texture)
        {
            return;
        }

        if (!IsEnabledCompressedFormat(internalformat))
        {
            Error(GL.INVALID_ENUM);
            return;
        }

        if (level < 0 || level > MaxLevel || width < 0 || height < 0 || width > MaxSize >> level || height > MaxSize >> level || border != 0
            || (target != GL.TEXTURE_2D && width != height)
            || (level > 0 && (!BitOperations.IsPow2(Math.Max(width, 1)) || !BitOperations.IsPow2(Math.Max(height, 1))))
            || data.Length != S3tc.DataLength(internalformat, width, height))
        {
            Error(GL.INVALID_VALUE);
            return;
        }

        if (!CompressedSizeAllowed(internalformat, level, width, height))
        {
            Error(GL.INVALID_OPERATION);
            return;
        }

        var image = WebGLImage.ForTexture(width, height, internalformat, 0);
        S3tc.Decode(internalformat, data, width, height, image.Color!, width, 0, 0);
        StoreImage(texture, face, level, image);
    }

    // WEBGL_compressed_texture_s3tc requires width << level and height << level
    // to be multiples of 4. WEBGL_compressed_texture_s3tc_srgb requires
    // multiples of 4 at level 0, and 0, 1, 2 or a multiple of 4 above it.
    private static bool CompressedSizeAllowed(int format, int level, int width, int height)
    {
        if (S3tc.IsLinearFormat(format))
        {
            return ((long)width << level) % 4 == 0 && ((long)height << level) % 4 == 0;
        }

        if (level == 0)
        {
            return width % 4 == 0 && height % 4 == 0;
        }

        return (width is 0 or 1 or 2 || width % 4 == 0) && (height is 0 or 1 or 2 || height % 4 == 0);
    }

    public void CompressedTexSubImage2D(int target, int level, int xoffset, int yoffset, int width, int height, int format, ReadOnlySpan<byte> data)
    {
        if (TextureFor(target, out var face) is not { } texture)
        {
            return;
        }

        if (!IsEnabledCompressedFormat(format))
        {
            Error(GL.INVALID_ENUM);
            return;
        }

        if (level < 0 || level > MaxLevel || width < 0 || height < 0 || xoffset < 0 || yoffset < 0
            || data.Length != S3tc.DataLength(format, width, height))
        {
            Error(GL.INVALID_VALUE);
            return;
        }

        if (texture.Faces[face][level] is not { } image || image.Format != format)
        {
            Error(GL.INVALID_OPERATION);
            return;
        }

        if (xoffset + width > image.Width || yoffset + height > image.Height)
        {
            Error(GL.INVALID_VALUE);
            return;
        }

        // Both extensions: the region starts on a block and covers whole
        // blocks, or reaches the full width or height of the level.
        if (xoffset % 4 != 0 || yoffset % 4 != 0 || (width % 4 != 0 && width != image.Width) || (height % 4 != 0 && height != image.Height))
        {
            Error(GL.INVALID_OPERATION);
            return;
        }

        S3tc.Decode(format, data, width, height, image.Color!, image.Width, xoffset, yoffset);
    }

    public void GenerateMipmap(int target)
    {
        if (TextureForParameter(target) is not { } texture)
        {
            return;
        }

        var faces = texture.Faces;
        foreach (var levels in faces)
        {
            if (levels[0] is not { Depth: null, IsSrgb: false, IsCompressed: false } base0 || !BitOperations.IsPow2(Math.Max(base0.Width, 1)) || !BitOperations.IsPow2(Math.Max(base0.Height, 1))
                || base0.Width != faces[0][0]!.Width || base0.Format != faces[0][0]!.Format)
            {
                Error(GL.INVALID_OPERATION);
                return;
            }
        }

        foreach (var levels in faces)
        {
            var level = 0;
            while (levels[level] is { } parent && (parent.Width > 1 || parent.Height > 1))
            {
                var (width, height) = (Math.Max(1, parent.Width / 2), Math.Max(1, parent.Height / 2));
                var child = WebGLImage.ForTexture(width, height, parent.Format, parent.Type);
                if (parent.Floats is { } parentFloats)
                {
                    Downsample(parentFloats, parent.Width, parent.Height, child);
                }
                else
                {
                    Downsample(parent.Color!, parent.Width, parent.Height, child.Color!, width, height);
                }

                level++;
                if (!StoreImage(texture, Array.IndexOf(faces, levels), level, child))
                {
                    return;
                }
            }
        }
    }

    // A 2×2 box filter; a side of 1 repeats its last texel.
    private static void Downsample(byte[] source, int sourceWidth, int sourceHeight, byte[] color, int width, int height)
    {
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var (x0, y0) = (Math.Min(2 * x, sourceWidth - 1), Math.Min(2 * y, sourceHeight - 1));
                var (x1, y1) = (Math.Min(2 * x + 1, sourceWidth - 1), Math.Min(2 * y + 1, sourceHeight - 1));
                for (var c = 0; c < 4; c++)
                {
                    var sum = source[(y0 * sourceWidth + x0) * 4 + c] + source[(y0 * sourceWidth + x1) * 4 + c]
                        + source[(y1 * sourceWidth + x0) * 4 + c] + source[(y1 * sourceWidth + x1) * 4 + c];
                    color[(y * width + x) * 4 + c] = (byte)((sum + 2) / 4);
                }
            }
        }
    }

    private static void Downsample(float[] source, int sourceWidth, int sourceHeight, WebGLImage target)
    {
        var (color, width, height) = (target.Floats!, target.Width, target.Height);
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var (x0, y0) = (Math.Min(2 * x, sourceWidth - 1), Math.Min(2 * y, sourceHeight - 1));
                var (x1, y1) = (Math.Min(2 * x + 1, sourceWidth - 1), Math.Min(2 * y + 1, sourceHeight - 1));
                for (var c = 0; c < 4; c++)
                {
                    color[(y * width + x) * 4 + c] = target.Store((source[(y0 * sourceWidth + x0) * 4 + c] + source[(y0 * sourceWidth + x1) * 4 + c]
                        + source[(y1 * sourceWidth + x0) * 4 + c] + source[(y1 * sourceWidth + x1) * 4 + c]) / 4);
                }
            }
        }
    }

    public void CopyTexImage2D(int target, int level, int internalformat, int x, int y, int width, int height, int border)
    {
        // EXT_sRGB adds its formats to texImage2D only.
        if (IsSrgbFormat(internalformat))
        {
            Error(GL.INVALID_ENUM);
            return;
        }

        if (CheckImageSpecification(target, level, internalformat, width, height, border, internalformat, GL.UNSIGNED_BYTE, out var texture, out var face) == 0)
        {
            return;
        }

        if (ReadSource(internalformat) is not { } source)
        {
            return;
        }

        if (FeedsBack(texture!, face, level))
        {
            Error(GL.INVALID_OPERATION);
            return;
        }

        var image = WebGLImage.ForTexture(width, height, internalformat, GL.UNSIGNED_BYTE);
        CopyRegion(source, x, y, width, height, image, 0, 0);
        StoreImage(texture!, face, level, image);
    }

    public void CopyTexSubImage2D(int target, int level, int xoffset, int yoffset, int x, int y, int width, int height)
    {
        if (TextureFor(target, out var face) is not { } texture)
        {
            return;
        }

        if (level < 0 || level > MaxLevel || width < 0 || height < 0 || xoffset < 0 || yoffset < 0)
        {
            Error(GL.INVALID_VALUE);
            return;
        }

        if (texture.Faces[face][level] is not { } image)
        {
            Error(GL.INVALID_OPERATION);
            return;
        }

        if (xoffset + width > image.Width || yoffset + height > image.Height)
        {
            Error(GL.INVALID_VALUE);
            return;
        }

        // A float, depth or compressed texture is not a copy target.
        if (image.Color is null || image.IsCompressed)
        {
            Error(GL.INVALID_OPERATION);
            return;
        }

        if (ReadSource(image.Format) is not { } source)
        {
            return;
        }

        if (FeedsBack(texture, face, level))
        {
            Error(GL.INVALID_OPERATION);
            return;
        }

        CopyRegion(source, x, y, width, height, image, xoffset, yoffset);
    }

    // The color image a copy reads, after the framebuffer and format checks
    // of OpenGL ES 2.0 §3.7.2.
    private WebGLImage? ReadSource(int format)
    {
        if (!FramebufferComplete())
        {
            return null;
        }

        if (ColorTarget() is not { } source)
        {
            Error(GL.INVALID_OPERATION);
            return null;
        }

        // A copy converts between fixed-point images only; a float color
        // buffer has no fixed-point texture to copy into.
        // An sRGB image copies only to and from sRGB images, as OpenGL ES 3.0
        // §3.8.5 requires, so the bytes need no conversion.
        if ((format is GL.RGBA or GL.ALPHA or GL.LUMINANCE_ALPHA or GLExt.SRGB_ALPHA_EXT && !source.HasAlpha) || source.Floats is not null
            || IsSrgbFormat(format) != source.IsSrgb)
        {
            Error(GL.INVALID_OPERATION);
            return null;
        }

        return source;
    }

    private bool FeedsBack(WebGLTexture texture, int face, int level) =>
        _framebuffer is { } framebuffer && framebuffer.Attachments.TryGetValue(GL.COLOR_ATTACHMENT0, out var attachment)
        && attachment is WebGLAttachment.Texture { Tex: var attached, Face: var attachedFace, Level: var attachedLevel }
        && attached == texture && attachedFace == face && attachedLevel == level;

    // WebGL 1.0 §5.14.8: pixels outside the framebuffer copy as zero.
    private static void CopyRegion(WebGLImage source, int x, int y, int width, int height, WebGLImage target, int x0, int y0)
    {
        Span<byte> rgba = stackalloc byte[4];
        for (var row = 0; row < height; row++)
        {
            for (var column = 0; column < width; column++)
            {
                var (sx, sy) = (x + column, y + row);
                if (sx >= 0 && sy >= 0 && sx < source.Width && sy < source.Height)
                {
                    source.Color.AsSpan((sy * source.Width + sx) * 4, 4).CopyTo(rgba);
                }
                else
                {
                    rgba.Clear();
                }

                Encode(rgba, target.Format, target.Type);
                rgba.CopyTo(target.Color.AsSpan(((y0 + row) * target.Width + x0 + column) * 4));
            }
        }
    }

    // Renderbuffers (WebGL 1.0 §5.14.7).
    public WebGLRenderbuffer CreateRenderbuffer() => new(this);

    public void BindRenderbuffer(int target, WebGLRenderbuffer? renderbuffer)
    {
        if (!Live(renderbuffer))
        {
            return;
        }

        if (target != GL.RENDERBUFFER)
        {
            Error(GL.INVALID_ENUM);
            return;
        }

        if (renderbuffer is not null)
        {
            renderbuffer.EverBound = true;
        }

        _renderbuffer = renderbuffer;
    }

    public void RenderbufferStorage(int target, int internalformat, int width, int height)
    {
        var floatFormat = (internalformat == GLExt.RGBA32F_EXT && _colorBufferFloat is not null)
            || (internalformat is GLExt.RGBA16F_EXT or GLExt.RGB16F_EXT && _colorBufferHalfFloat is not null)
            || (internalformat == GLExt.SRGB8_ALPHA8_EXT && _srgb is not null);
        if (target != GL.RENDERBUFFER || !(internalformat is GL.RGBA4 or GL.RGB565 or GL.RGB5_A1 or GL.DEPTH_COMPONENT16 or GL.STENCIL_INDEX8 or GL.DEPTH_STENCIL || floatFormat))
        {
            Error(GL.INVALID_ENUM);
            return;
        }

        if (_renderbuffer is not { } renderbuffer)
        {
            Error(GL.INVALID_OPERATION);
            return;
        }

        if (width < 0 || height < 0 || width > MaxSize || height > MaxSize)
        {
            Error(GL.INVALID_VALUE);
            return;
        }

        var image = WebGLImage.ForRenderbuffer(width, height, internalformat);
        if (!image.TryCharge(_host.Pixels))
        {
            Error(GL.OUT_OF_MEMORY);
            return;
        }

        renderbuffer.Image?.Lease?.Release();
        renderbuffer.Image = image;
        renderbuffer.InternalFormat = internalformat;
    }

    public object? GetRenderbufferParameter(int target, int pname)
    {
        if (target != GL.RENDERBUFFER)
        {
            Error(GL.INVALID_ENUM);
            return null;
        }

        if (_renderbuffer is not { } renderbuffer)
        {
            Error(GL.INVALID_OPERATION);
            return null;
        }

        var format = renderbuffer.InternalFormat;
        var (r, g, b, a, depth, stencil) = format switch
        {
            GL.RGBA4 => (4, 4, 4, 4, 0, 0),
            GL.RGB565 => (5, 6, 5, 0, 0, 0),
            GL.RGB5_A1 => (5, 5, 5, 1, 0, 0),
            GL.DEPTH_COMPONENT16 => (0, 0, 0, 0, 16, 0),
            GL.STENCIL_INDEX8 => (0, 0, 0, 0, 0, 8),
            GLExt.RGBA32F_EXT => (32, 32, 32, 32, 0, 0),
            GLExt.RGBA16F_EXT => (16, 16, 16, 16, 0, 0),
            GLExt.RGB16F_EXT => (16, 16, 16, 0, 0, 0),
            GLExt.SRGB8_ALPHA8_EXT => (8, 8, 8, 8, 0, 0),
            _ => (0, 0, 0, 0, 24, 8),
        };
        switch (pname)
        {
            case GL.RENDERBUFFER_WIDTH:
                return renderbuffer.Image?.Width ?? 0;
            case GL.RENDERBUFFER_HEIGHT:
                return renderbuffer.Image?.Height ?? 0;
            case GL.RENDERBUFFER_INTERNAL_FORMAT:
                return format;
            case GL.RENDERBUFFER_RED_SIZE:
                return renderbuffer.Image is null ? 0 : r;
            case GL.RENDERBUFFER_GREEN_SIZE:
                return renderbuffer.Image is null ? 0 : g;
            case GL.RENDERBUFFER_BLUE_SIZE:
                return renderbuffer.Image is null ? 0 : b;
            case GL.RENDERBUFFER_ALPHA_SIZE:
                return renderbuffer.Image is null ? 0 : a;
            case GL.RENDERBUFFER_DEPTH_SIZE:
                return renderbuffer.Image is null ? 0 : depth;
            case GL.RENDERBUFFER_STENCIL_SIZE:
                return renderbuffer.Image is null ? 0 : stencil;
            default:
                Error(GL.INVALID_ENUM);
                return null;
        }
    }

    public void DeleteRenderbuffer(WebGLRenderbuffer? renderbuffer)
    {
        if (!Owns(renderbuffer) || renderbuffer is null || renderbuffer.Deleted)
        {
            return;
        }

        renderbuffer.Deleted = true;
        if (_renderbuffer == renderbuffer)
        {
            _renderbuffer = null;
        }

        Detach(renderbuffer);
        renderbuffer.Image?.Lease?.Release();
    }

    public bool IsRenderbuffer(WebGLRenderbuffer? renderbuffer) => renderbuffer is { Deleted: false, EverBound: true } && IsCurrent(renderbuffer);

    // Framebuffers (WebGL 1.0 §5.14.6).
    public WebGLFramebuffer CreateFramebuffer() => new(this);

    public void BindFramebuffer(int target, WebGLFramebuffer? framebuffer)
    {
        if (!Live(framebuffer))
        {
            return;
        }

        if (target != GL.FRAMEBUFFER)
        {
            Error(GL.INVALID_ENUM);
            return;
        }

        if (framebuffer is not null)
        {
            framebuffer.EverBound = true;
        }

        _framebuffer = framebuffer;
    }

    public void DeleteFramebuffer(WebGLFramebuffer? framebuffer)
    {
        if (!Owns(framebuffer) || framebuffer is null || framebuffer.Deleted)
        {
            return;
        }

        framebuffer.Deleted = true;
        if (_framebuffer == framebuffer)
        {
            _framebuffer = null;
        }
    }

    public bool IsFramebuffer(WebGLFramebuffer? framebuffer) => framebuffer is { Deleted: false, EverBound: true } && IsCurrent(framebuffer);

    // Deleting an object detaches it from the bound framebuffer.
    private void Detach(WebGLObject value)
    {
        if (_framebuffer is not { } framebuffer)
        {
            return;
        }

        foreach (var (point, attachment) in framebuffer.Attachments.ToList())
        {
            if (attachment.Object == value)
            {
                framebuffer.Attachments.Remove(point);
            }
        }
    }

    // WEBGL_draw_buffers adds COLOR_ATTACHMENT1 to COLOR_ATTACHMENT3.
    private bool IsAttachmentPoint(int attachment) =>
        attachment is GL.COLOR_ATTACHMENT0 or GL.DEPTH_ATTACHMENT or GL.STENCIL_ATTACHMENT or GL.DEPTH_STENCIL_ATTACHMENT
        || (_drawBuffers is not null && attachment is > GL.COLOR_ATTACHMENT0 and < GL.COLOR_ATTACHMENT0 + GlslLimits.MaxDrawBuffersWebGL);

    private WebGLFramebuffer? AttachmentTarget(int target, int attachment)
    {
        if (target != GL.FRAMEBUFFER || !IsAttachmentPoint(attachment))
        {
            Error(GL.INVALID_ENUM);
            return null;
        }

        if (_framebuffer is null)
        {
            Error(GL.INVALID_OPERATION);
        }

        return _framebuffer;
    }

    public void FramebufferRenderbuffer(int target, int attachment, int renderbuffertarget, WebGLRenderbuffer? renderbuffer)
    {
        if (!Live(renderbuffer) || AttachmentTarget(target, attachment) is not { } framebuffer)
        {
            return;
        }

        if (renderbuffertarget != GL.RENDERBUFFER)
        {
            Error(GL.INVALID_ENUM);
            return;
        }

        SetAttachment(framebuffer, attachment, renderbuffer is null ? null : new WebGLAttachment.Renderbuffer(renderbuffer));
    }

    public void FramebufferTexture2D(int target, int attachment, int textarget, WebGLTexture? texture, int level)
    {
        if (!Live(texture) || AttachmentTarget(target, attachment) is not { } framebuffer)
        {
            return;
        }

        var face = textarget == GL.TEXTURE_2D ? 0 : Array.IndexOf(CubeFaces, textarget);
        if (face < 0)
        {
            Error(GL.INVALID_ENUM);
            return;
        }

        if (texture is not null && level != 0)
        {
            Error(GL.INVALID_VALUE);
            return;
        }

        if (texture is not null && texture.Target != (textarget == GL.TEXTURE_2D ? GL.TEXTURE_2D : GL.TEXTURE_CUBE_MAP))
        {
            Error(GL.INVALID_OPERATION);
            return;
        }

        SetAttachment(framebuffer, attachment, texture is null ? null : new WebGLAttachment.Texture(texture, face, level));
    }

    private static void SetAttachment(WebGLFramebuffer framebuffer, int attachment, WebGLAttachment? value)
    {
        if (value is null)
        {
            framebuffer.Attachments.Remove(attachment);
        }
        else
        {
            framebuffer.Attachments[attachment] = value;
        }
    }

    public object? GetFramebufferAttachmentParameter(int target, int attachment, int pname)
    {
        if (AttachmentTarget(target, attachment) is not { } framebuffer)
        {
            return null;
        }

        framebuffer.Attachments.TryGetValue(attachment, out var value);
        switch (pname)
        {
            case GL.FRAMEBUFFER_ATTACHMENT_OBJECT_TYPE:
                return value switch
                {
                    WebGLAttachment.Renderbuffer => GL.RENDERBUFFER,
                    WebGLAttachment.Texture => GL.TEXTURE,
                    _ => GL.NONE,
                };
            case GL.FRAMEBUFFER_ATTACHMENT_OBJECT_NAME when value is not null:
                return value.Object;
            case GL.FRAMEBUFFER_ATTACHMENT_TEXTURE_LEVEL when value is WebGLAttachment.Texture texture:
                return texture.Level;
            case GL.FRAMEBUFFER_ATTACHMENT_TEXTURE_CUBE_MAP_FACE when value is WebGLAttachment.Texture texture:
                return texture.Tex.Target == GL.TEXTURE_CUBE_MAP ? CubeFaces[texture.Face] : 0;
            case GLExt.FRAMEBUFFER_ATTACHMENT_COMPONENT_TYPE_EXT when value is not null && UnclampedColors:
                return value.Image?.Floats is not null ? GL.FLOAT : GLExt.UNSIGNED_NORMALIZED_EXT;
            case GLExt.FRAMEBUFFER_ATTACHMENT_COLOR_ENCODING_EXT when value is not null && _srgb is not null:
                return value.Image?.IsSrgb == true ? GLExt.SRGB_EXT : GL.LINEAR;
            default:
                Error(value is null ? GL.INVALID_OPERATION : GL.INVALID_ENUM);
                return null;
        }
    }

    public int CheckFramebufferStatus(int target)
    {
        if (_lost)
        {
            return GL.FRAMEBUFFER_UNSUPPORTED;
        }

        if (target != GL.FRAMEBUFFER)
        {
            Error(GL.INVALID_ENUM);
            return 0;
        }

        return _framebuffer is null ? GL.FRAMEBUFFER_COMPLETE : Status(_framebuffer);
    }

    // OpenGL ES 2.0 §4.4.5 with the WebGL 1.0 §6.6 rules for DEPTH_STENCIL.
    private static int Status(WebGLFramebuffer framebuffer)
    {
        var attachments = framebuffer.Attachments;
        if (attachments.Count == 0)
        {
            return GL.FRAMEBUFFER_INCOMPLETE_MISSING_ATTACHMENT;
        }

        if (attachments.ContainsKey(GL.DEPTH_STENCIL_ATTACHMENT) && (attachments.ContainsKey(GL.DEPTH_ATTACHMENT) || attachments.ContainsKey(GL.STENCIL_ATTACHMENT))
            || attachments.ContainsKey(GL.DEPTH_ATTACHMENT) && attachments.ContainsKey(GL.STENCIL_ATTACHMENT))
        {
            return GL.FRAMEBUFFER_UNSUPPORTED;
        }

        // WEBGL_draw_buffers: one image at two color attachment points.
        var colors = attachments.Where(static a => a.Key is >= GL.COLOR_ATTACHMENT0 and < GL.COLOR_ATTACHMENT0 + 16).Select(static a => a.Value).ToList();
        if (colors.Distinct().Count() != colors.Count)
        {
            return GL.FRAMEBUFFER_UNSUPPORTED;
        }

        (int Width, int Height)? size = null;
        foreach (var (point, attachment) in attachments)
        {
            if (attachment.Image is not { Width: > 0, Height: > 0 } image)
            {
                return GL.FRAMEBUFFER_INCOMPLETE_ATTACHMENT;
            }

            var fits = point switch
            {
                // WEBGL_color_buffer_float, which OES_texture_float enables:
                // a float texture renders only as RGBA.
                >= GL.COLOR_ATTACHMENT0 and < GL.COLOR_ATTACHMENT0 + GlslLimits.MaxDrawBuffersWebGL => attachment is WebGLAttachment.Texture
                    ? image.Format is GL.RGBA or GLExt.SRGB_ALPHA_EXT || (image.Format == GL.RGB && image.Floats is null)
                    : image.Format is GL.RGBA4 or GL.RGB565 or GL.RGB5_A1 or GLExt.RGBA32F_EXT or GLExt.RGBA16F_EXT or GLExt.RGB16F_EXT or GLExt.SRGB8_ALPHA8_EXT,
                GL.DEPTH_ATTACHMENT => image.Format is GL.DEPTH_COMPONENT16 or GL.DEPTH_COMPONENT,
                GL.STENCIL_ATTACHMENT => image.Format == GL.STENCIL_INDEX8,
                _ => image.Format == GL.DEPTH_STENCIL,
            };
            if (!fits)
            {
                return GL.FRAMEBUFFER_INCOMPLETE_ATTACHMENT;
            }

            if (size is { } known && known != (image.Width, image.Height))
            {
                return GL.FRAMEBUFFER_INCOMPLETE_DIMENSIONS;
            }

            size = (image.Width, image.Height);
        }

        return GL.FRAMEBUFFER_COMPLETE;
    }

    private bool FramebufferComplete()
    {
        if (_framebuffer is not null && Status(_framebuffer) != GL.FRAMEBUFFER_COMPLETE)
        {
            Error(GL.INVALID_FRAMEBUFFER_OPERATION);
            return false;
        }

        return true;
    }

    private WebGLImage? ColorTarget() => _framebuffer is null
        ? _drawingBuffer?.Pixels
        : _framebuffer.Attachments.TryGetValue(GL.COLOR_ATTACHMENT0, out var attachment) ? attachment.Image : null;

    // WEBGL_draw_buffers: the color images that draws and clears write, with
    // their draw buffer index.
    private List<(WebGLImage Image, int Buffer)> DrawTargets()
    {
        var targets = new List<(WebGLImage Image, int Buffer)>();
        if (_framebuffer is null)
        {
            if (_defaultDrawBuffer == GL.BACK && _drawingBuffer?.Pixels is { } pixels)
            {
                targets.Add((pixels, 0));
            }

            return targets;
        }

        var buffers = _framebuffer.DrawBuffers;
        for (var i = 0; i < buffers.Length; i++)
        {
            if (buffers[i] != GL.NONE && _framebuffer.Attachments.TryGetValue(buffers[i], out var attachment) && attachment.Image is { } image)
            {
                targets.Add((image, i));
            }
        }

        return targets;
    }

    private float[]? DepthTarget() => _framebuffer is null
        ? _drawingBuffer?.Pixels?.Depth
        : (_framebuffer.Attachments.GetValueOrDefault(GL.DEPTH_ATTACHMENT) ?? _framebuffer.Attachments.GetValueOrDefault(GL.DEPTH_STENCIL_ATTACHMENT))?.Image?.Depth;

    private byte[]? StencilTarget() => _framebuffer is null
        ? _drawingBuffer?.Pixels?.Stencil
        : (_framebuffer.Attachments.GetValueOrDefault(GL.STENCIL_ATTACHMENT) ?? _framebuffer.Attachments.GetValueOrDefault(GL.DEPTH_STENCIL_ATTACHMENT))?.Image?.Stencil;

    private (int Width, int Height) TargetSize() => _framebuffer is null
        ? (DrawingBufferWidth, DrawingBufferHeight)
        : _framebuffer.Attachments.Values.Select(static a => a.Image).OfType<WebGLImage>().Select(static i => (i.Width, i.Height)).FirstOrDefault();

    /// <summary>
    /// <c>readPixels</c> (WebGL 1.0 §5.14.12): RGBA and UNSIGNED_BYTE into a
    /// <c>Uint8Array</c>, rows from the bottom. Pixels outside the framebuffer
    /// leave the destination as it was.
    /// </summary>
    public void ReadPixels(int x, int y, int width, int height, int format, int type, Span<byte> pixels, WebGLArrayKind kind)
    {
        if (kind == WebGLArrayKind.Unknown || width < 0 || height < 0)
        {
            Error(GL.INVALID_VALUE);
            return;
        }

        if (format is not (GL.ALPHA or GL.RGB or GL.RGBA) || type is not (GL.UNSIGNED_BYTE or GL.UNSIGNED_SHORT_5_6_5 or GL.UNSIGNED_SHORT_4_4_4_4 or GL.UNSIGNED_SHORT_5_5_5_1 or GL.FLOAT))
        {
            Error(GL.INVALID_ENUM);
            return;
        }

        if (!FramebufferComplete())
        {
            return;
        }

        // WEBGL_color_buffer_float: a float color buffer reads as RGBA FLOAT
        // into a Float32Array, a fixed-point one as RGBA UNSIGNED_BYTE.
        var floats = ColorTarget()?.Floats is not null;
        var allowed = floats ? type == GL.FLOAT && kind == WebGLArrayKind.Float32 : type == GL.UNSIGNED_BYTE && kind == WebGLArrayKind.Uint8;
        if (format != GL.RGBA || !allowed)
        {
            Error(GL.INVALID_OPERATION);
            return;
        }

        if (ColorTarget() is not { } source)
        {
            Error(GL.INVALID_OPERATION);
            return;
        }

        var pixelBytes = floats ? 16 : 4;
        var stride = Align(width * pixelBytes, Gl.PackAlignment);
        if (width > 0 && height > 0 && (long)stride * (height - 1) + width * pixelBytes > pixels.Length)
        {
            Error(GL.INVALID_OPERATION);
            return;
        }

        var opaque = _framebuffer is null && !Attributes.Alpha;
        for (var row = 0; row < height; row++)
        {
            var sy = y + row;
            if (sy < 0 || sy >= source.Height)
            {
                continue;
            }

            for (var column = 0; column < width; column++)
            {
                var sx = x + column;
                if (sx < 0 || sx >= source.Width)
                {
                    continue;
                }

                if (source.Floats is { } texels)
                {
                    for (var c = 0; c < 4; c++)
                    {
                        BinaryPrimitives.WriteSingleLittleEndian(pixels[(row * stride + column * 16 + c * 4)..], texels[(sy * source.Width + sx) * 4 + c]);
                    }

                    continue;
                }

                var target = pixels.Slice(row * stride + column * 4, 4);
                source.Color.AsSpan((sy * source.Width + sx) * 4, 4).CopyTo(target);
                if (opaque)
                {
                    target[3] = 255;
                }
            }
        }
    }
}
