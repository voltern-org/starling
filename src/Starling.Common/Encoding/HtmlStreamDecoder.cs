// SPDX-License-Identifier: Apache-2.0
using System.Buffers;
using System.Text;

namespace Starling.Common.Encoding;

/// <summary>Decodes successive chunks of one HTML response. The caller owns the stream.
/// <paramref name="parentEncoding"/> is the encoding a nested document inherits, or null.</summary>
public sealed class HtmlStreamDecoder(Stream stream, string? contentType, int maxBytes, string? parentEncoding)
{
    private const int ChunkSize = 16384;
    private const int PrescanWaitBytes = 1024;
    private Decoder? _decoder;
    private LegacyDecoder? _legacy;
    private string? _name;
    private int _charCapacity;
    private (Task<int> Read, byte[] Buffer)? _pending;

    internal HtmlEncodingSniffer.Prescan? Scan { get; init; }
    internal bool PlainText { get; init; }

    public int BytesRead { get; private set; }
    public bool Complete { get; private set; }

    /// <summary>The last chunk flushes the decoder and can contain no text.</summary>
    public async Task<DecodedHtml> ReadAsync(CancellationToken ct)
    {
        var bytes = ArrayPool<byte>.Shared.Rent(ChunkSize);
        try
        {
            var buffer = bytes.AsMemory(0, ChunkSize);
            var skip = 0;
            int count;
            if (_name is null)
            {
                count = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
                if (buffer.Span[..count] is [0xEF] or [0xEF, 0xBB] or [0xFE] or [0xFF])
                {
                    var needed = buffer.Span[0] == 0xEF ? 3 : 2;
                    count += await stream.ReadAtLeastAsync(buffer[count..], needed - count, false, ct).ConfigureAwait(false);
                }

                var bom = HtmlEncodingSniffer.SniffBom(buffer.Span[..count]);
                skip = bom?.Length ?? 0;
                _name = bom?.Name ?? HtmlEncodingSniffer.TransportEncoding(contentType);
                if (PlainText)
                {
                    _name ??= WhatwgEncodingLabels.Canonical.Utf8;
                }
                if (_name is null && count is > 0 and < PrescanWaitBytes)
                {
                    count = await PrescanAsync(buffer, count, ct).ConfigureAwait(false);
                }

                _name ??= HtmlEncodingSniffer.DetermineEncodingName(contentType, buffer.Span[..count], parentEncoding, Scan);
                _legacy = LegacyDecoder.Create(_name);
                if (_legacy is null)
                {
                    var encoding = HtmlEncodingSniffer.DecoderFor(_name);
                    _decoder = encoding.GetDecoder();
                    _charCapacity = encoding.GetMaxCharCount(ChunkSize);
                }
            }
            else if (_pending is { } pending)
            {
                count = await pending.Read.WaitAsync(ct).ConfigureAwait(false);
                pending.Buffer.AsSpan(0, count).CopyTo(buffer.Span);
                _pending = null;
            }
            else
            {
                count = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
            }

            if (count > maxBytes - BytesRead)
            {
                throw new IOException($"The response body is larger than {maxBytes} bytes.");
            }

            Complete |= count == 0;
            BytesRead += count;
            if (_name == WhatwgEncodingLabels.Canonical.Replacement)
            {
                return new DecodedHtml(BytesRead == count && count > 0 ? "\uFFFD" : "", _name);
            }

            if (_legacy is not null)
            {
                return new DecodedHtml(_legacy.Read(buffer.Span[skip..count], Complete), _name);
            }

            var chars = ArrayPool<char>.Shared.Rent(_charCapacity);
            try
            {
                var written = _decoder!.GetChars(buffer.Span[skip..count], chars, Complete);
                return new DecodedHtml(new string(chars, 0, written), _name);
            }
            finally
            {
                ArrayPool<char>.Shared.Return(chars);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(bytes);
        }
    }

    // HTML §13.2.3.2 allows a short wait, not a stall until the body ends.
    private async Task<int> PrescanAsync(Memory<byte> buffer, int count, CancellationToken ct)
    {
        Task? limit = null;
        byte[]? extra = null;
        while (count < PrescanWaitBytes)
        {
            // A later meta tag can still override an ASCII XML declaration.
            _name = HtmlEncodingSniffer.PrescanMeta(buffer.Span[..count], Scan, allowXmlFallback: false);
            if (_name is not null)
            {
                break;
            }

            // A timed-out read still owns its memory. Never let it write into a returned pool buffer.
            extra ??= new byte[PrescanWaitBytes];
            var read = stream.ReadAsync(extra.AsMemory(), ct).AsTask();
            if (!read.IsCompleted)
            {
                // Slow XML declarations can take several turns. While the first declaration
                // is incomplete, bound the wait for progress on each network read.
                if (buffer.Span[..count].StartsWith("<?xml"u8) && !buffer.Span[..count].Contains((byte)'>'))
                {
                    limit = null;
                }
                limit ??= Task.Delay(TimeSpan.FromMilliseconds(500), ct);
                if (await Task.WhenAny(read, limit).ConfigureAwait(false) == limit)
                {
                    _pending = (read, extra);
                    ct.ThrowIfCancellationRequested();
                    break;
                }
            }

            var received = await read.ConfigureAwait(false);
            if (received == 0)
            {
                Complete = true;
                break;
            }

            extra.AsSpan(0, received).CopyTo(buffer.Span[count..]);
            count += received;
        }

        return count;
    }
}
