// SPDX-License-Identifier: Apache-2.0
using System.Collections.Frozen;
using System.Reflection;

namespace Starling.Codecs;

/// <summary>
/// The raster image formats <see cref="NativeImageDecoder"/> decodes on this
/// host. GIF, BMP and ICO decode in managed code everywhere. PNG, JPEG, WebP
/// and AVIF use the platform codec. ImageIO reports its registered decoders.
/// A sample decode checks each remaining platform format.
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

    private static readonly Lazy<HostFormats> Host = new(Probe);

    /// <summary>One lowercase MIME type per decodable format, newest
    /// formats first: <c>image/avif</c> and <c>image/webp</c> lead when this
    /// host decodes them.</summary>
    public static IReadOnlyList<string> MimeTypes => Host.Value.MimeTypes;

    /// <summary>Whether this host decodes images of <paramref name="mimeType"/>.
    /// Only the essence counts: case, surrounding whitespace and parameters
    /// are ignored. Aliases such as <c>image/jpg</c> and
    /// <c>image/vnd.microsoft.icon</c> match their format. An empty or
    /// unknown type is false.</summary>
    public static bool CanDecode(ReadOnlySpan<char> mimeType)
    {
        var semicolon = mimeType.IndexOf(';');
        var essence = (semicolon < 0 ? mimeType : mimeType[..semicolon]).Trim(" \t\r\n");
        return FormatsBySpan.TryGetValue(essence, out var format) && Host.Value.Formats.Contains(format);
    }

    private static HostFormats Probe()
    {
        var formats = new HashSet<ImageFormat> { ImageFormat.Gif, ImageFormat.Bmp, ImageFormat.Ico };
        IImageDecoder? backend;
        try
        {
            backend = NativeImageDecoder.SelectBackend();
        }
        catch (ImageDecodeException)
        {
            backend = null;
        }

        if (backend is not null)
        {
            if (backend is Mac.ImageIODecoder)
            {
                try
                {
                    Mac.ImageIODecoder.AddSupportedFormats(formats);
                }
                catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
                {
                    // Fall back to the sample checks when the platform query is unavailable.
                }
            }

            foreach (var (format, sample) in new[]
            {
                (ImageFormat.Png, "probe.png"),
                (ImageFormat.Jpeg, "probe.jpg"),
                (ImageFormat.Webp, "probe.webp"),
                (ImageFormat.Avif, "probe.avif"),
            })
            {
                if (!formats.Contains(format) && Decodes(backend, sample))
                {
                    formats.Add(format);
                }
            }
        }

        var types = new List<string>();
        foreach (var (format, type) in CanonicalTypes)
        {
            if (formats.Contains(format))
            {
                types.Add(type);
            }
        }

        return new HostFormats(formats.ToFrozenSet(), types.AsReadOnly());
    }

    private static bool Decodes(IImageDecoder backend, string sample)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("Starling.Codecs.Probes." + sample)
            ?? throw new InvalidOperationException($"The probe sample {sample} is not embedded.");
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        try
        {
            backend.Decode(bytes).Dispose();
            return true;
        }
        catch (Exception ex) when (ex is ImageDecodeException or DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return false;
        }
    }

    private sealed record HostFormats(FrozenSet<ImageFormat> Formats, IReadOnlyList<string> MimeTypes);
}
