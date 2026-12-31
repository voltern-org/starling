// SPDX-License-Identifier: Apache-2.0
using Starling.Common.Encoding;

namespace Starling.Net;

// Common owns label resolution and decoding. Net can also use the optional
// Blood scanner in Codecs without introducing a reference cycle.
internal static class HtmlDecoding
{
#if STARLING_BLOOD_ENGINE
    private static readonly HtmlEncodingSniffer.Prescan Scan = Codecs.BloodNative.HtmlPrescan;
#else
    private const HtmlEncodingSniffer.Prescan? Scan = null;
#endif

    internal static DecodedHtml Decode(string? contentType, ReadOnlySpan<byte> body, string? parentEncoding) =>
        HtmlEncodingSniffer.Decode(contentType, body, parentEncoding, Scan);

    internal static string DetermineEncodingName(string? contentType, ReadOnlySpan<byte> body, string? parentEncoding) =>
        HtmlEncodingSniffer.DetermineEncodingName(contentType, body, parentEncoding, Scan);

    internal static HtmlStreamDecoder OpenStream(Stream stream, string? contentType, int maxBytes, string? parentEncoding, bool plainText = false) =>
        new(stream, contentType, maxBytes, parentEncoding) { Scan = Scan, PlainText = plainText };
}
