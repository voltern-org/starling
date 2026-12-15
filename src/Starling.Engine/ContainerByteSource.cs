// SPDX-License-Identifier: Apache-2.0
using System.Globalization;
using System.Net.Http.Headers;
using Mediana.IO;
using Starling.Net.Fetch;

namespace Starling.Engine;

internal sealed class ContainerByteSource : IRandomAccessByteSource
{
    // An index can trigger many tiny reads. Fetch each missing page once, with
    // a hard limit even when seeks repeatedly cancel outstanding requests.
    private const int PageSize = 256 * 1024;
    private const int MaxRequests = 512;

    private readonly NetworkResponse _first;
    private readonly Func<string, CancellationToken, Task<NetworkResponse?>> _fetchRange;
    private readonly int _length;
    private readonly Page?[] _pages;
    private int _requests;
    private int _position;
    private int _streamOffset;
    private bool _disposed;

    private sealed class Page(int size)
    {
        public byte[] Bytes { get; } = new byte[size];
        public int Count { get; set; }
    }

    public ContainerByteSource(NetworkResponse first, byte[] buffer, int read, int length,
        Func<string, CancellationToken, Task<NetworkResponse?>> fetchRange)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(length);
        ArgumentOutOfRangeException.ThrowIfNegative(read);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(read, Math.Min(buffer.Length, length));
        if (first.Status != 200 || first.Body is null || !ValidLength(first, length))
        {
            throw new IOException("Invalid initial media response.");
        }

        _first = first;
        _fetchRange = fetchRange;
        _length = length;
        _pages = new Page[1 + ((length - 1) / PageSize)];
        while (_streamOffset < read)
        {
            var page = GetPage(_streamOffset);
            page.Count = Math.Min(page.Bytes.Length, read - _streamOffset);
            buffer.AsSpan(_streamOffset, page.Count).CopyTo(page.Bytes);
            _streamOffset += page.Count;
        }
    }

    public long? Length => _length;

    public async ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken cancellationToken = default)
    {
        var count = await ReadAtAsync(_position, destination, cancellationToken).ConfigureAwait(false);
        _position += count;
        return count;
    }

    public async ValueTask<int> ReadAtAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        cancellationToken.ThrowIfCancellationRequested();
        if (offset >= _length || destination.IsEmpty)
        {
            return 0;
        }

        var page = GetPage((int)offset);
        var index = (int)offset % PageSize;
        if (index >= page.Count)
        {
            if (offset == _streamOffset)
            {
                // A cancelled HTTP read may leave the transport at an unknown offset.
                _streamOffset = -1;
                var read = await _first.Body!.ReadAsync(page.Bytes.AsMemory(index), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    throw new EndOfStreamException("Truncated media response.");
                }

                page.Count = index + read;
                _streamOffset = (int)offset + read;
            }
            else
            {
                await FillPageAsync(page, (int)offset - index, cancellationToken).ConfigureAwait(false);
            }
        }

        var count = Math.Min(destination.Length, page.Count - index);
        page.Bytes.AsMemory(index, count).CopyTo(destination);
        return count;
    }

    private Page GetPage(int offset)
    {
        var number = offset / PageSize;
        return _pages[number] ??= new Page(Math.Min(PageSize, _length - (number * PageSize)));
    }

    private async Task FillPageAsync(Page page, int start, CancellationToken ct)
    {
        if (++_requests > MaxRequests)
        {
            throw new IOException("Media range request limit exceeded.");
        }

        var from = start + page.Count;
        var to = start + page.Bytes.Length - 1;
        await using var response = await _fetchRange(FormattableString.Invariant($"bytes={from}-{to}"), ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (response?.Body is not { } body || response.Type != _first.Type
            || response.Headers.Get("ETag") != _first.Headers.Get("ETag")
            || response.Headers.Get("Last-Modified") != _first.Headers.Get("Last-Modified"))
        {
            throw new IOException("Missing or changed media response.");
        }

        // RFC 9110 §14.2: a server may ignore Range and send the whole representation.
        if (response.Status == 200 && ValidLength(response, _length))
        {
            var offset = 0;
            while (offset < _length)
            {
                var whole = GetPage(offset);
                await body.ReadExactlyAsync(whole.Bytes, ct).ConfigureAwait(false);
                whole.Count = whole.Bytes.Length;
                offset += whole.Count;
            }

            return;
        }

        if (response.Status != 206 || !ValidLength(response, to - from + 1)
            || !ContentRangeHeaderValue.TryParse(response.Headers.Get("Content-Range"), out var range)
            || !range.Unit.Equals("bytes", StringComparison.OrdinalIgnoreCase)
            || range.From != from || range.To != to || range.Length != _length)
        {
            throw new IOException("Invalid media byte range.");
        }

        await body.ReadExactlyAsync(page.Bytes.AsMemory(page.Count), ct).ConfigureAwait(false);
        page.Count = page.Bytes.Length;
    }

    private static bool ValidLength(NetworkResponse response, int expected) =>
        (response.Headers.Get("Content-Encoding") is not { } coding || coding.Equals("identity", StringComparison.OrdinalIgnoreCase))
        && (response.Headers.Get("Content-Length") is not { } length
            || (int.TryParse(length, NumberStyles.None, CultureInfo.InvariantCulture, out var count) && count == expected));

    public ValueTask DisposeAsync()
    {
        _disposed = true;
        Array.Clear(_pages);
        return ValueTask.CompletedTask;
    }
}
