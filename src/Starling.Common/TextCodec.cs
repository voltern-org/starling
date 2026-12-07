// SPDX-License-Identifier: Apache-2.0
using System.Text;
using System.Text.Unicode;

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

    public TextDecoder(string label, bool fatal, bool ignoreBom)
    {
        Encoding = label.Trim().ToLowerInvariant() switch
        {
            "" or "unicode-1-1-utf-8" or "unicode11utf8" or "unicode20utf8" or "utf-8" or "utf8" or "x-unicode20utf8" => "utf-8",
            "utf-16" or "utf-16le" => "utf-16le",
            "utf-16be" => "utf-16be",
            _ => throw new ArgumentOutOfRangeException(nameof(label), "Unsupported TextDecoder encoding"),
        };
        _codec = Encoding switch
        {
            "utf-16le" => new UnicodeEncoding(false, false, fatal),
            "utf-16be" => new UnicodeEncoding(true, false, fatal),
            _ => new UTF8Encoding(false, fatal),
        };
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
