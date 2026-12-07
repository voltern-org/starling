using Starling.Common.Image;

namespace Starling.Codecs;

/// <summary>
/// Decodes a compressed image byte stream into a backend-neutral
/// <see cref="DecodedImage"/> (straight RGBA8888, top-down, tightly packed).
/// </summary>
/// <remarks>
/// Each platform backend (macOS ImageIO, Windows WIC, Linux libturbojpeg or libavif) implements this. <see cref="NativeImageDecoder"/> selects the backend through <see cref="OperatingSystem"/>
/// runtime guards.
/// </remarks>
internal interface IImageDecoder
{
    /// <summary>
    /// Decode <paramref name="bytes"/> — a complete encoded image file
    /// (PNG, JPEG, WebP or AVIF) — into a <see cref="DecodedImage"/>. The caller owns the
    /// returned image and must dispose it.
    /// </summary>
    /// <exception cref="ImageDecodeException">
    /// The bytes are not a recognised image, are truncated/corrupt, or the
    /// platform codec rejected them.
    /// </exception>
    DecodedImage Decode(ReadOnlySpan<byte> bytes);
}
