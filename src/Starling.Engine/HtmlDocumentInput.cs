// SPDX-License-Identifier: Apache-2.0
using System.Globalization;
using Starling.Common.Encoding;
using Starling.Dom;
using Starling.Html;
using Starling.Net;

namespace Starling.Engine;

/// <summary>Owns navigation input across parser pauses and frame boundaries.</summary>
internal sealed class HtmlDocumentInput : IAsyncDisposable
{
    private readonly StarlingHttpClient.DocumentTransfer _transfer;
    private readonly LoadTail? _steps;
    private readonly CancellationTokenSource _deadline;
    private readonly DynamicMarkupInsertion _parser;
    private readonly HtmlStreamDecoder _decoder;
    private readonly long _length;

    public HtmlDocumentInput(StarlingHttpClient.DocumentTransfer transfer, LoadTail? steps, string type)
    {
        _transfer = transfer;
        _steps = steps;
        _deadline = new CancellationTokenSource(transfer.Timeout);
        _parser = DynamicMarkupInsertion.For(Document);
        var headers = transfer.Response.Headers;
        Document.ContentType = type;
        _decoder = HtmlDecoding.OpenStream(transfer.Response.Body!, headers.GetLast("Content-Type"),
            GuardedFetch.MaxResponseBytes, parentEncoding: null, plainText: type == "text/plain");
        _length = long.TryParse(headers.GetFirst("Content-Length"), NumberStyles.None, CultureInfo.InvariantCulture, out var length) ? length : -1;
    }

    public Document Document { get; } = new() { AllowDeclarativeShadowRoots = true };
    public bool Complete => _decoder.Complete;
    public bool ReadyForPaint => _steps is { HandedBack: false } && Document.Body?.FirstChild is not null;

    public async Task ReadAsync(CancellationToken ct)
    {
        if (_length > GuardedFetch.MaxResponseBytes)
        {
            throw new IOException($"The response body is larger than {GuardedFetch.MaxResponseBytes} bytes.");
        }

        using var cancellation = ct.Register(static state => ((CancellationTokenSource)state!).Cancel(), _deadline);
        try
        {
            do
            {
                // The decoder owns the buffers. Only the page turn may mutate the tree.
                var read = _decoder.ReadAsync(_deadline.Token);
                if (_steps is { HandedBack: true } && !read.IsCompleted)
                {
                    await _steps.WaitOutsideAsync(read, ct).ConfigureAwait(false);
                }

                var chunk = await read.ConfigureAwait(false);
                Document.CharacterSet = chunk.EncodingName;
                _parser.FeedPageParser(chunk.Text, Complete);
                // Consume EOF when all declared bytes arrived, so the first
                // script can see the completed navigation timing.
            } while (!Complete && (_decoder.BytesRead == _length || (!_parser.HostDrivesParser && !ReadyForPaint)));
        }
        catch (OperationCanceledException ex)
        {
            ct.ThrowIfCancellationRequested();
            throw new IOException($"The response body did not arrive within {_transfer.Timeout}.", ex);
        }
    }

    public ValueTask DisposeAsync()
    {
        _deadline.Cancel();
        _deadline.Dispose();
        return _transfer.DisposeAsync();
    }
}
