// SPDX-License-Identifier: Apache-2.0
using System.Text;

namespace Starling.Bindings.Streams;

/// <summary>
/// The UTF-8 encoder of a <c>TextEncoderStream</c>
/// (<see href="https://encoding.spec.whatwg.org/#interface-textencoderstream"/>).
/// A leading surrogate at the end of a chunk waits for the next chunk, so a
/// surrogate pair split across chunks encodes as one scalar value.
/// </summary>
internal sealed class Utf8StreamEncoder
{
    private readonly Encoder _encoder = Encoding.UTF8.GetEncoder();

    /// <summary>Encodes one chunk. Returns an empty array when the chunk
    /// produces no bytes.</summary>
    public byte[] Encode(string chunk)
    {
        ArgumentNullException.ThrowIfNull(chunk);
        return Encode(chunk, flush: false);
    }

    /// <summary>The bytes for a leading surrogate left at the end of the
    /// stream: U+FFFD, or nothing.</summary>
    public byte[] Flush() => Encode([], flush: true);

    private byte[] Encode(ReadOnlySpan<char> chars, bool flush)
    {
        int length = _encoder.GetByteCount(chars, flush);
        byte[] bytes = length == 0 ? [] : new byte[length];
        // GetBytes updates the encoder even when a trailing surrogate produces no bytes.
        _encoder.GetBytes(chars, bytes, flush);
        return bytes;
    }
}
