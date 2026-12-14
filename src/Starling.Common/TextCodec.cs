// SPDX-License-Identifier: Apache-2.0
using System.Buffers;
using System.Text;
using System.Text.Unicode;
using Starling.Common.Encoding;

namespace Starling.Common;

public readonly record struct TextEncoderEncodeIntoResult(int Read, int Written);
public readonly record struct TextDecodeOptions(bool Stream);

public sealed class TextEncoder
{
    public string Encoding => "utf-8";

    public byte[] Encode(string source) => System.Text.Encoding.UTF8.GetBytes(source);

    public TextEncoderEncodeIntoResult EncodeInto(string source, Span<byte> destination)
    {
        ArgumentNullException.ThrowIfNull(source);
        Utf8.FromUtf16(source, destination, out int read, out int written);
        return new(read, written);
    }
}

public sealed class TextDecoder
{
    private static readonly UTF8Encoding StrictUtf8 = new(true, true);
    private static readonly UnicodeEncoding StrictUtf16Le = new(false, true, true);
    private static readonly UnicodeEncoding StrictUtf16Be = new(true, true, true);

    private readonly System.Text.Encoding _codec;
    private Decoder? _decoder;
    private bool _bomSeen;

    static TextDecoder()
    {
        // The legacy encodings come from the code pages provider.
        System.Text.Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    public TextDecoder(string label, bool fatal, bool ignoreBom)
    {
        // The replacement encoding has no decoder.
        var canonical = WhatwgEncodingLabels.TryGetCanonicalName(label);
        if (canonical is null or WhatwgEncodingLabels.Canonical.Replacement)
        {
            throw new ArgumentOutOfRangeException(nameof(label), "Unsupported TextDecoder encoding");
        }

        Encoding = canonical switch
        {
            WhatwgEncodingLabels.Canonical.Utf8 => "utf-8",
            WhatwgEncodingLabels.Canonical.Utf16Le => "utf-16le",
            WhatwgEncodingLabels.Canonical.Utf16Be => "utf-16be",
            _ => canonical.ToLowerInvariant(),
        };
        try
        {
            _codec = Encoding switch
            {
                "utf-16le" => fatal ? StrictUtf16Le : System.Text.Encoding.Unicode,
                "utf-16be" => fatal ? StrictUtf16Be : System.Text.Encoding.BigEndianUnicode,
                "utf-8" => fatal ? StrictUtf8 : System.Text.Encoding.UTF8,
                _ => System.Text.Encoding.GetEncoding(
                    canonical,
                    EncoderFallback.ReplacementFallback,
                    fatal ? DecoderFallback.ExceptionFallback : DecoderFallback.ReplacementFallback),
            };
        }
        catch (ArgumentException)
        {
            throw new ArgumentOutOfRangeException(nameof(label), "Unsupported TextDecoder encoding");
        }

        Fatal = fatal;
        IgnoreBOM = ignoreBom;
    }

    public string Encoding
    {
        get;
    }
    public bool Fatal
    {
        get;
    }
    public bool IgnoreBOM
    {
        get;
    }

    public string Decode(ReadOnlySpan<byte> bytes, TextDecodeOptions options)
    {
        if (_decoder is null)
        {
            if (!options.Stream && _codec is UTF8Encoding or UnicodeEncoding)
            {
                var bom = _codec.Preamble;
                return _codec.GetString(!IgnoreBOM && bytes.StartsWith(bom) ? bytes[bom.Length..] : bytes);
            }

            _decoder = _codec.GetDecoder();
            _bomSeen = false;
        }

        var decoder = _decoder;
        if (!options.Stream)
        {
            _decoder = null;
        }

        int capacity = _codec.GetMaxCharCount(bytes.Length);
        char[]? rented = null;
        Span<char> chars = capacity <= 256 ? stackalloc char[capacity] : (rented = ArrayPool<char>.Shared.Rent(capacity));
        try
        {
            int count = decoder.GetChars(bytes, chars, flush: !options.Stream);
            int start = !IgnoreBOM && !_bomSeen && count > 0 && chars[0] == '\uFEFF' ? 1 : 0;
            _bomSeen |= count > 0;
            return new string(chars[start..count]);
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<char>.Shared.Return(rented);
            }
        }
    }
}
