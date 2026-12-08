// SPDX-License-Identifier: Apache-2.0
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

        Encoding = canonical.ToLowerInvariant();
        try
        {
            _codec = Encoding switch
            {
                "utf-16le" => new UnicodeEncoding(false, false, fatal),
                "utf-16be" => new UnicodeEncoding(true, false, fatal),
                "utf-8" => new UTF8Encoding(false, fatal),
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
            _decoder = _codec.GetDecoder();
            _bomSeen = false;
        }

        var decoder = _decoder;
        if (!options.Stream)
        {
            _decoder = null;
        }

        var chars = new char[_codec.GetMaxCharCount(bytes.Length)];
        int count = decoder.GetChars(bytes, chars, flush: !options.Stream);
        int start = !IgnoreBOM && !_bomSeen && count > 0 && chars[0] == '\uFEFF' ? 1 : 0;
        _bomSeen |= count > 0;
        return new string(chars, start, count - start);
    }
}
