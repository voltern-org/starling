// SPDX-License-Identifier: Apache-2.0
using System.Collections.Frozen;
using System.Reflection;

namespace Starling.Codecs;

/// <summary>
/// Raster formats available to Starling. AVIF support depends on the host codec.
/// </summary>
/// <remarks>SVG is not a raster format and is never listed here.</remarks>
public static class ImageDecodeSupport
{
    private static readonly FrozenDictionary<string, ImageFormat> FormatsByType = new Dictionary<string, ImageFormat>(StringComparer.OrdinalIgnoreCase)
    {
        ["image/avif"] = ImageFormat.Avif,
        ["image/webp"] = ImageFormat.Webp,
        ["image/png"] = ImageFormat.Png,
        ["image/jpeg"] = ImageFormat.Jpeg,
        ["image/jpg"] = ImageFormat.Jpeg,
        ["image/pjpeg"] = ImageFormat.Jpeg,
        ["image/gif"] = ImageFormat.Gif,
        ["image/bmp"] = ImageFormat.Bmp,
        ["image/x-ms-bmp"] = ImageFormat.Bmp,
        ["image/x-icon"] = ImageFormat.Ico,
        ["image/vnd.microsoft.icon"] = ImageFormat.Ico,
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenDictionary<string, ImageFormat>.AlternateLookup<ReadOnlySpan<char>> FormatsBySpan =
        FormatsByType.GetAlternateLookup<ReadOnlySpan<char>>();

    private static readonly (ImageFormat Format, string MimeType)[] CanonicalTypes =
    [
        (ImageFormat.Avif, "image/avif"),
        (ImageFormat.Webp, "image/webp"),
        (ImageFormat.Png, "image/png"),
        (ImageFormat.Jpeg, "image/jpeg"),
        (ImageFormat.Gif, "image/gif"),
        (ImageFormat.Bmp, "image/bmp"),
        (ImageFormat.Ico, "image/x-icon"),
    ];

    private static readonly Lazy<bool> Avif = new(ProbeAvif);
    private static readonly Lazy<IReadOnlyList<string>> SupportedTypes = new(() =>
        Array.AsReadOnly(CanonicalTypes.Where(entry => IsSupported(entry.Format)).Select(entry => entry.MimeType).ToArray()));

    /// <summary>One lowercase MIME type per decodable format, newest
    /// formats first: <c>image/avif</c> and <c>image/webp</c> lead when this
    /// host decodes them.</summary>
    public static IReadOnlyList<string> MimeTypes => SupportedTypes.Value;

    /// <summary>Whether this host decodes images of <paramref name="mimeType"/>.
    /// Only the essence counts: case, surrounding whitespace and parameters
    /// are ignored. Aliases such as <c>image/jpg</c> and
    /// <c>image/vnd.microsoft.icon</c> match their format. An empty or
    /// unknown type is false.</summary>
    public static bool CanDecode(ReadOnlySpan<char> mimeType)
    {
        var semicolon = mimeType.IndexOf(';');
        var essence = (semicolon < 0 ? mimeType : mimeType[..semicolon]).Trim(" \t\r\n");
        return FormatsBySpan.TryGetValue(essence, out var format) && IsSupported(format);
    }

    private static bool IsSupported(ImageFormat format) => format != ImageFormat.Avif || Avif.Value;

    private static bool ProbeAvif()
    {
        if (OperatingSystem.IsMacOS())
        {
            try
            {
                if (Mac.ImageIODecoder.HasRegisteredAvifDecoder())
                {
                    return true;
                }
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
            {
                // The sample also works on hosts without the decoder registry API.
            }
        }

        const string resource = "Starling.Codecs.Probes.probe.avif";
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(resource)
            ?? throw new InvalidOperationException($"Missing embedded image probe: {resource}.");
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        try
        {
            NativeImageDecoder.SelectBackend().Decode(bytes).Dispose();
            return true;
        }
        catch (Exception ex) when (ex is ImageDecodeException or DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return false;
        }
    }
}
