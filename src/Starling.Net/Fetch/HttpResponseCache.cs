// SPDX-License-Identifier: Apache-2.0
using System.Diagnostics;
using System.Globalization;
using Microsoft.Extensions.Caching.Memory;
using Starling.Net.Http;
using ZiggyCreatures.Caching.Fusion;
using CacheControl = System.Net.Http.Headers.CacheControlHeaderValue;
using EntityTag = System.Net.Http.Headers.EntityTagHeaderValue;

namespace Starling.Net.Fetch;

internal sealed partial class HttpResponseCache : IDisposable
{
    private const int MaxBody = 4 * 1024 * 1024;
    private const int Capacity = 32 * 1024 * 1024;
    private readonly MemoryCache _memory = new(new MemoryCacheOptions { SizeLimit = Capacity });
    private readonly FusionCache _cache;
    private readonly TimeProvider _clock;
    private readonly Lock _gate = new();
    private long _generation;
    private bool _disposed;

    public HttpResponseCache(TimeProvider clock, HttpCachePersistence persistence)
    {
        _clock = clock;
        _cache = new FusionCache(new FusionCacheOptions { DisableTagging = true }, _memory);
        if (persistence is HttpCachePersistence.Directory directory)
        {
            _snapshot = OpenSnapshot(directory.FilePath);
        }
    }

    internal sealed record Entry(Site Site, Dictionary<string, string?> Vary, HttpHeaders Headers, byte[] Body)
    {
        public required string Reason { get; init; }
        public required ConnectionSecurity Security { get; init; }
        public required DateTimeOffset Received { get; init; }
        public required TimeSpan InitialAge { get; init; }
        public required TimeSpan Lifetime { get; init; }
        public required CacheControl Control { get; init; }

        public bool Matches(Site site, HttpHeaders request)
        {
            if (Site != site)
            {
                return false;
            }

            foreach (var (name, value) in Vary)
            {
                if (request.Get(name) != value)
                {
                    return false;
                }
            }

            return true;
        }

        public HttpStreamResponse Open(TimeSpan age, HttpStreamResponse? validation)
        {
            var headers = Headers.Clone();
            headers.Set("Age", ((long)age.TotalSeconds).ToString(CultureInfo.InvariantCulture));
            var now = Stopwatch.GetTimestamp();
            return new HttpStreamResponse(200, Reason, headers, new MemoryStream(Body, writable: false))
            {
                Security = Security,
                RequestStart = validation?.RequestStart ?? now,
                ResponseStart = validation?.ResponseStart ?? now,
                Connection = validation?.Connection,
            };
        }

        public long Size
        {
            get
            {
                long size = Body.Length + 1024 + 2L * Reason.Length;
                foreach (var (name, value) in Headers)
                {
                    size += 64 + 2L * (name.Length + value.Length);
                }

                foreach (var (name, value) in Vary)
                {
                    size += 64 + 2L * (name.Length + (value?.Length ?? 0));
                }

                return size;
            }
        }
    }

    internal readonly record struct Probe(string Key, Site? Site, long Generation, Entry? Validator, HttpStreamResponse? Hit)
    {
        public bool ConflictsWith(HttpStreamResponse response) => response.StatusCode == 304 && Validator is not null
            && response.Headers.GetSingle("ETag") is { } tag
            && (!EntityTag.TryParse(tag, out var updated) || !EntityTag.TryParse(Validator.Headers.GetSingle("ETag"), out var stored)
                || updated.Tag != stored.Tag || (!updated.IsWeak && stored.IsWeak));
    }

    public Probe Lookup(HttpRequest request, Site? site, RequestCache mode)
    {
        var key = (request.Url with { Fragment = null }).ToString();
        var headers = request.Headers;
        var control = Directives(headers);
        if (site is null || mode == RequestCache.NoStore || request.Method != "GET" || !request.Body.IsEmpty
            || control is null or { NoStore: true } || headers.Contains("Range") || headers.Contains("Authorization")
            || headers.Contains("Cookie") || headers.Contains("If-Match") || headers.Contains("If-None-Match")
            || headers.Contains("If-Modified-Since") || headers.Contains("If-Unmodified-Since") || headers.Contains("If-Range")
            || request.Url.Username is { Length: > 0 } || request.Url.Password is { Length: > 0 })
        {
            return new(key, null, 0, null, null);
        }

        lock (_gate)
        {
            var probe = new Probe(key, site, _generation, null, null);
            if (_disposed || mode == RequestCache.Reload)
            {
                return probe;
            }

            foreach (var entry in Variants(key))
            {
                if (!entry.Matches(site, headers))
                {
                    continue;
                }

                var resident = _clock.GetUtcNow() - entry.Received;
                var age = entry.InitialAge + (resident > TimeSpan.Zero ? resident : TimeSpan.Zero);
                var fresh = age < entry.Lifetime;
                var allowStale = mode is RequestCache.ForceCache or RequestCache.OnlyIfCached && !entry.Control.MustRevalidate;
                if (mode != RequestCache.NoCache && !control.NoCache && !entry.Control.NoCache && (fresh || allowStale)
                    && (control.MaxAge is not { } max || (max > TimeSpan.Zero && age <= max))
                    && (control.MinFresh is not { } min || entry.Lifetime - age >= min))
                {
                    return probe with { Hit = entry.Open(age, null) };
                }

                if (entry.Headers.GetSingle("ETag") is { } tag && EntityTag.TryParse(tag, out var parsed) && parsed.Tag != "*")
                {
                    headers.Set("If-None-Match", tag);
                }

                if (Date(entry.Headers, "Last-Modified") is { } modified)
                {
                    headers.Set("If-Modified-Since", modified.ToString("R", CultureInfo.InvariantCulture));
                }

                return headers.Contains("If-None-Match") || headers.Contains("If-Modified-Since")
                    ? probe with { Validator = entry } : probe;
            }

            return probe;
        }
    }

    public async ValueTask<HttpStreamResponse> ReceiveAsync(Probe probe, HttpRequest request, HttpStreamResponse response)
    {
        if (request.Method is not ("GET" or "HEAD" or "OPTIONS" or "TRACE") && response.StatusCode is >= 200 and < 400)
        {
            lock (_gate)
            {
                if (!_disposed)
                {
                    // An older GET may still be streaming when the write completes.
                    _generation++;
                    _cache.Remove(probe.Key);
                }
            }
        }

        if (probe.Site is not { } site)
        {
            return response;
        }

        var previous = probe.Validator;
        var validated = response.StatusCode == 304 && previous is not null;
        if (!validated && response.StatusCode != 200)
        {
            return response;
        }

        var headers = validated ? Merge(previous!.Headers, response.Headers) : response.Headers;
        var now = _clock.GetUtcNow();
        var date = Date(headers, "Date") ?? now;
        var age = headers.GetFirst("Age") is not { } value ? 0
            : uint.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) ? seconds : uint.MaxValue;
        var delay = Stopwatch.GetElapsedTime(response.RequestStart, response.ResponseStart);
        var correctedAge = TimeSpan.FromSeconds(age) + delay;
        var control = Directives(headers);
        var vary = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var cacheable = control is { NoStore: false } && !headers.Contains("Content-Range") && !headers.Contains("Set-Cookie")
            && (control.MaxAge.HasValue || headers.Contains("Expires") || headers.Contains("ETag") || headers.Contains("Last-Modified"));
        foreach (var name in FetchHeaderRules.ExtractListValues(headers, "Vary"))
        {
            if (name == "*" || !MimeTypeRecord.IsToken(name))
            {
                cacheable = false;
                break;
            }

            vary[name] = request.Headers.Get(name);
        }

        long? length = long.TryParse(headers.GetSingle("Content-Length"), CultureInfo.InvariantCulture, out var declared) ? declared : null;
        if (!cacheable || length > MaxBody)
        {
            Replace(probe, request.Headers, null);
            if (!validated)
            {
                return response;
            }
        }

        var entry = new Entry(site, vary, headers.Clone(), validated ? previous!.Body : [])
        {
            Reason = validated ? previous!.Reason : response.ReasonPhrase,
            Security = response.Security,
            Received = now,
            InitialAge = now - date > correctedAge ? now - date : correctedAge,
            Lifetime = control?.MaxAge ?? (Date(headers, "Expires") - date) ?? TimeSpan.Zero,
            Control = control ?? new CacheControl(),
        };

        if (!validated)
        {
            response.Body = new CaptureStream(response.Body, length, bytes => Replace(probe, request.Headers, entry with { Body = bytes }));
            return response;
        }

        if (cacheable)
        {
            Replace(probe, request.Headers, entry);
        }

        await response.DisposeAsync().ConfigureAwait(false);
        return entry.Open(entry.InitialAge, response);
    }

    private Entry[] Variants(string key) => _cache.TryGet<Entry[]>(key) is { HasValue: true } found ? found.Value : [];

    private void Replace(Probe probe, HttpHeaders request, Entry? replacement)
    {
        lock (_gate)
        {
            if (_disposed || probe.Generation != _generation)
            {
                return;
            }

            var entries = new List<Entry>();
            long size = 2L * probe.Key.Length;
            if (replacement is not null)
            {
                entries.Add(replacement);
                size += replacement.Size;
            }

            foreach (var old in Variants(probe.Key))
            {
                if (!old.Matches(probe.Site!, request) && entries.Count < 8 && size + old.Size <= 16 * 1024 * 1024)
                {
                    entries.Add(old);
                    size += old.Size;
                }
            }

            if (entries.Count == 0)
            {
                _cache.Remove(probe.Key);
                return;
            }

            Store(probe.Key, entries.ToArray(), size);
        }
    }

    // Retain stale validators independently of HTTP freshness (RFC 9111 §4.2).
    private void Store(string key, Entry[] entries, long size) =>
        _cache.Set(key, entries, new FusionCacheEntryOptions(TimeSpan.FromDays(1)) { Size = size });

    private static CacheControl? Directives(HttpHeaders headers) => headers.Get("Cache-Control") is not { } value
        ? new CacheControl() : CacheControl.TryParse(value, out var parsed) ? parsed : null;

    private static DateTimeOffset? Date(HttpHeaders headers, string name) =>
        DateTimeOffset.TryParseExact(headers.GetSingle(name), "R", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date) ? date : null;

    private static HttpHeaders Merge(HttpHeaders stored, HttpHeaders update)
    {
        var result = stored.Clone();
        result.RemoveAll("Age");
        result.RemoveAll("Date");
        foreach (var (name, value) in update.Entries)
        {
            if (!name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)
                && !name.Equals("Content-Encoding", StringComparison.OrdinalIgnoreCase)
                && !name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase))
            {
                result.Set(name, value);
            }
        }

        return result;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            try
            {
                if (_snapshot is not null)
                {
                    using (_snapshot)
                    {
                        SaveSnapshot(_snapshot);
                    }
                }
            }
            finally
            {
                _cache.Dispose();
                _memory.Dispose();
            }
        }
    }

    // Publish only at EOF. A short read, cancellation or early disposal must never cache a prefix.
    private sealed class CaptureStream(Stream source, long? length, Action<byte[]> store) : Stream
    {
        private MemoryStream? _copy = new();

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer) => Capture(buffer, source.Read(buffer));

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var count = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            return Capture(buffer.Span, count);
        }

        private int Capture(ReadOnlySpan<byte> buffer, int count)
        {
            if (_copy is { } copy && !buffer.IsEmpty)
            {
                if (count == 0 || copy.Length + count > MaxBody)
                {
                    _copy = null;
                    if (count == 0 && (length is null || length == copy.Length))
                    {
                        store(copy.ToArray());
                    }

                    copy.Dispose();
                }
                else
                {
                    copy.Write(buffer[..count]);
                }
            }

            return count;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _copy?.Dispose();
                source.Dispose();
            }

            base.Dispose(disposing);
        }

        public override bool CanRead => source.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
