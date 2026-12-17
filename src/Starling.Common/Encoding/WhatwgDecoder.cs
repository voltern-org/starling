// SPDX-License-Identifier: Apache-2.0
namespace Starling.Common.Encoding;

/// <summary>The Encoding Standard's "decode" and "UTF-8 decode" hooks
/// (<see href="https://encoding.spec.whatwg.org/#specification-hooks"/>).
/// Malformed input becomes U+FFFD.</summary>
public static class WhatwgDecoder
{
    static WhatwgDecoder()
    {
        System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
    }

    /// <summary>"decode": a byte order mark selects UTF-8 or UTF-16 and is
    /// dropped; otherwise <paramref name="fallbackEncodingName"/>, an Encoding
    /// Standard name, decodes the bytes.</summary>
    public static string Decode(ReadOnlySpan<byte> bytes, string fallbackEncodingName)
        => HtmlEncodingSniffer.DecodeWith(fallbackEncodingName, bytes).Text;

    /// <summary>"UTF-8 decode": drops a UTF-8 byte order mark only.</summary>
    public static string Utf8Decode(ReadOnlySpan<byte> bytes) =>
        System.Text.Encoding.UTF8.GetString(bytes is [0xEF, 0xBB, 0xBF, ..] ? bytes[3..] : bytes);
}
