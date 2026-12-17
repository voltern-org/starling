// SPDX-License-Identifier: Apache-2.0
using System.Buffers;
using System.Globalization;
using System.Text;
using Starling.Common.Encoding;
using Starling.Dom;
using Starling.Html;
using Starling.Net;

namespace Starling.Engine;

/// <summary>Decodes the navigation response across parser pauses at blocking scripts.</summary>
internal sealed class HtmlDocumentInput : IAsyncDisposable
{
    private readonly StarlingHttpClient.DocumentTransfer _transfer;
    private readonly CancellationTokenSource _deadline;
    private readonly DynamicMarkupInsertion _parser;
    private Decoder? _decoder;
    private int _remaining = GuardedFetch.MaxResponseBytes;

    public HtmlDocumentInput(StarlingHttpClient.DocumentTransfer transfer)
    {
        _transfer = transfer;
        _deadline = new CancellationTokenSource(transfer.Timeout);
        _parser = DynamicMarkupInsertion.For(Document);
    }

    public Document Document { get; } = new() { AllowDeclarativeShadowRoots = true };
    public bool Complete { get; private set; }

    public async Task ReadAsync(CancellationToken ct)
    {
        using var cancellation = ct.Register(static state => ((CancellationTokenSource)state!).Cancel(), _deadline);
        var stream = _transfer.Response.Body!;
        var bytes = ArrayPool<byte>.Shared.Rent(16384);
        var chars = ArrayPool<char>.Shared.Rent(16384);
        try
        {
            if (_decoder is null)
            {
                var headers = _transfer.Response.Headers;
                if (long.TryParse(headers.GetFirst("Content-Length"), NumberStyles.None, CultureInfo.InvariantCulture, out var length)
                    && length > _remaining)
                {
                    throw TooLarge();
                }

                var type = headers.GetLast("Content-Type");
                var count = await stream.ReadAtLeastAsync(bytes, 3, false, _deadline.Token).ConfigureAwait(false);
                var bom = HtmlEncodingSniffer.SniffBom(bytes.AsSpan(0, count));
                var name = bom?.Name ?? HtmlEncodingSniffer.TransportEncoding(type);
                while (name is null)
                {
                    // A split, unquoted label can look valid before the tag ends.
                    var prefix = Math.Min(count, HtmlEncodingSniffer.PrescanLength);
                    var end = bytes.AsSpan(0, prefix).LastIndexOf((byte)'>');
                    name = HtmlEncodingSniffer.PrescanMeta(bytes.AsSpan(0, end + 1));
                    if (name is not null || count >= HtmlEncodingSniffer.PrescanLength)
                    {
                        break;
                    }

                    var read = await stream.ReadAsync(bytes.AsMemory(count), _deadline.Token).ConfigureAwait(false);
                    if (read == 0)
                    {
                        break;
                    }

                    count += read;
                }

                name ??= HtmlEncodingSniffer.DetermineEncodingName(type, bytes.AsSpan(0, count));
                Document.CharacterSet = name;
                _decoder = HtmlEncodingSniffer.DecoderFor(name).GetDecoder();
                _remaining -= count;
                Feed(bytes.AsSpan(0, count)[(bom?.Length ?? 0)..], chars, final: false);
                // When the first read already holds the declared body, consume
                // EOF now so script sees the completed navigation timing.
                if (_parser.HostDrivesParser && count != length)
                {
                    return;
                }
            }

            do
            {
                var count = await stream.ReadAsync(bytes, _deadline.Token).ConfigureAwait(false);
                if (count > _remaining)
                {
                    throw TooLarge();
                }

                _remaining -= count;
                Feed(bytes.AsSpan(0, count), chars, final: count == 0);
                if (count == 0)
                {
                    Complete = true;
                    return;
                }
            } while (!_parser.HostDrivesParser);
        }
        catch (OperationCanceledException ex)
        {
            ct.ThrowIfCancellationRequested();
            throw new IOException($"The response body did not arrive within {_transfer.Timeout}.", ex);
        }
        finally
        {
            ArrayPool<char>.Shared.Return(chars);
            ArrayPool<byte>.Shared.Return(bytes);
        }
    }

    private void Feed(ReadOnlySpan<byte> bytes, Span<char> chars, bool final)
    {
        if (Document.CharacterSet == WhatwgEncodingLabels.Canonical.Replacement)
        {
            if (final)
            {
                _parser.FeedPageParser(_remaining == GuardedFetch.MaxResponseBytes ? "" : "\uFFFD", final: true);
            }

            return;
        }

        bool done;
        do
        {
            _decoder!.Convert(bytes, chars, final, out var consumed, out var written, out done);
            _parser.FeedPageParser(chars[..written], final && done);
            bytes = bytes[consumed..];
        } while (!done);
    }

    private static IOException TooLarge() => new($"The response body is larger than {GuardedFetch.MaxResponseBytes} bytes.");

    public ValueTask DisposeAsync()
    {
        _deadline.Dispose();
        return _transfer.DisposeAsync();
    }
}
