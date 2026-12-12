// SPDX-License-Identifier: Apache-2.0
using System.Runtime.InteropServices;

namespace Starling.Paint.Vello;

/// <summary>Return values of the <c>starling_image_*</c> exports in codecs.rs.</summary>
internal enum CodecStatus
{
    Ok = 0,
    InvalidArgument = 1,
    InvalidImage = 2,
    LimitExceeded = 3,
    Unsupported = 4,
    EncodeFailed = 5,
    Panic = 6,
}

/// <summary>Format codes of the <c>starling_image_*</c> exports in codecs.rs.</summary>
internal enum CodecFormat : uint
{
    Unknown = 0,
    Png = 1,
    Jpeg = 2,
    Gif = 3,
    Webp = 4,
    Bmp = 5,
}

internal static partial class VelloNative
{
    private const string Library = "starling_vello";

    [LibraryImport(Library, EntryPoint = "starling_image_info")]
    internal static partial CodecStatus ImageInfo(ReadOnlySpan<byte> data, nuint length, CodecFormat format, out uint width, out uint height);

    /// <summary><paramref name="output"/> holds exactly width * height * 4 bytes for the dimensions <see cref="ImageInfo"/> reports.</summary>
    [LibraryImport(Library, EntryPoint = "starling_image_decode")]
    internal static partial CodecStatus ImageDecode(ReadOnlySpan<byte> data, nuint length, CodecFormat format, Span<byte> output, nuint outputLength);

    /// <summary>On success <paramref name="encoded"/> is native memory; release it with <see cref="ImageFree"/>.</summary>
    [LibraryImport(Library, EntryPoint = "starling_image_encode")]
    internal static partial CodecStatus ImageEncode(ReadOnlySpan<byte> rgba, nuint rgbaLength, uint width, uint height, CodecFormat format, byte quality, out nint encoded, out nuint encodedLength);

    [LibraryImport(Library, EntryPoint = "starling_image_free")]
    internal static partial void ImageFree(nint data, nuint length);
}
