using System.Runtime.Versioning;
using Starling.Common.Image;

namespace Starling.Codecs.Linux;

/// <summary>
/// Linux codecs for AVIF and scaled JPEG decoding.
/// </summary>
[SupportedOSPlatform("linux")]
internal sealed class LinuxImageDecoder : IImageDecoder
{
    public DecodedImage Decode(ReadOnlySpan<byte> bytes)
    {
        var format = ImageFormatSniffer.Detect(bytes);
        try
        {
            return format switch
            {
                ImageFormat.Jpeg => LibJpegDecoder.Decode(bytes),
                ImageFormat.Avif => LibAvifDecoder.Decode(bytes),
                ImageFormat.Png or ImageFormat.Webp => throw new ImageDecodeException(
                    $"The {format} image exceeds the full-size decode limit. Linux has no scaled decoder for this format."),
                _ => throw new ImageDecodeException($"No native Linux decoder for {format}."),
            };
        }
        catch (ImageDecodeException)
        {
            throw;
        }
        catch (DllNotFoundException ex)
        {
            throw new ImageDecodeException(
                $"Linux backend: native codec library for '{format}' is not installed " +
                "(JPEG needs libturbojpeg.so.0 and AVIF needs libavif.so.16).", ex);
        }
        catch (Exception ex)
        {
            throw new ImageDecodeException($"Linux backend: native decode of '{format}' failed.", ex);
        }
    }
}
