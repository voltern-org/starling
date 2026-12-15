// SPDX-License-Identifier: Apache-2.0
using System.Buffers.Binary;
using System.Collections.Concurrent;
using Mediana.IO;
using Starling.Codecs;
using Starling.Common.Image;
using Starling.Common.Media;
using Starling.Dom;
using Starling.Dom.Media;
using Starling.Net;
using Starling.Net.Csp;
using Starling.Net.Fetch;
using Starling.Paint;
using StarlingUrl = global::Starling.Url.Url;

namespace Starling.Engine;

internal sealed partial class ImageFetcher
{
    private static readonly RequestMetadata AudioRequest = RequestMetadata.ScriptApi(RequestDestination.Audio);
    private static readonly RequestMetadata VideoRequest = RequestMetadata.ScriptApi(RequestDestination.Video);
    private static readonly RequestMetadata TrackRequest = RequestMetadata.ScriptApi(RequestDestination.Track);

    // HTML §4.8.11.11.3 track processing model: a potential-CORS request with the media element's CORS setting.
    // A response the page cannot read, such as an opaque one, fails like a network error.
    private async Task<byte[]?> FetchTrackAsync(TrackFetch fetch, CancellationToken ct)
    {
        try
        {
            var referrer = Js.Hosting.DocumentReferrers.ForElement(fetch.Track);
            var body = await ReadAsync(fetch.Url, fetch.Cors, referrer, TrackRequest, "*/*", ct).ConfigureAwait(false);
            return body is { CorsSameOrigin: true } response ? response.Bytes : null;
        }
        catch (IOException ex)
        {
            ImageFetcherLog.ImageFetchFailed(_log, fetch.Url.ToString(), ex.Message);
            return null;
        }
    }

    // Decoded samples a single resource may hold, as 32-bit floats.
    private const long MaxDecodedMediaBytes = 256L * 1024 * 1024;

    private BlobUrlStore BlobUrls => (_sharedHttp ??= _httpFactory()).BlobUrls;

    private const int MediaReadBytes = 64 * 1024;

    // A Layer III frame is at most 1441 bytes, so this holds two frame headers.
    private const int SniffBytes = 4096;

    private async Task<MediaFetchResult> FetchMediaAsync(MediaFetch.FromUrl fetch, MediaLoad load, CancellationToken ct)
    {
        var metadata = fetch.Element.LocalName == "video" ? VideoRequest : AudioRequest;
        var referrer = Js.Hosting.DocumentReferrers.ForElement(fetch.Element);
        if (fetch.Cors == ImageCorsMode.NoCors && _documentResponse is { } document && document.Url == fetch.Url)
        {
            _documentResponse = null;
            if (document.Body.Length > _limits.MaxResponseBytes || _client.Csp.BlocksRequest(metadata, "", fetch.Url, fetch.Url, 0))
            {
                return new MediaFetchResult.NetworkError();
            }

            return await Task.Run(() => load.DecodeAsync(document.Body, corsSameOrigin: true, ct), ct).ConfigureAwait(false);
        }

        if (fetch.Url.IsHttp || fetch.Url.IsHttps)
        {
            return await StreamMediaAsync(fetch, metadata, referrer, load, ct).ConfigureAwait(false);
        }

        (byte[] Bytes, bool CorsSameOrigin, StarlingUrl ResponseUrl)? body;
        try
        {
            body = await ReadAsync(fetch.Url, fetch.Cors, referrer, metadata, "*/*", ct).ConfigureAwait(false);
        }
        catch (IOException ex)
        {
            ImageFetcherLog.ImageFetchFailed(_log, fetch.Url.ToString(), ex.Message);
            return new MediaFetchResult.NetworkError();
        }

        if (body is not { } response)
        {
            return new MediaFetchResult.NetworkError();
        }

        return await Task.Run(() => load.DecodeAsync(response.Bytes, response.CorsSameOrigin, ct), ct).ConfigureAwait(false);
    }

    private async Task<MediaFetchResult> StreamMediaAsync(MediaFetch.FromUrl fetch, RequestMetadata metadata, ReferrerPolicy referrer,
        MediaLoad load, CancellationToken ct)
    {
        _sharedHttp ??= _httpFactory();
        var request = SubresourceRequest(fetch.Url, fetch.Cors, referrer, metadata, "*/*", range: null);
        try
        {
            var fetched = await _sharedHttp.FetchSubresourceStreamAsync(request, ct).ConfigureAwait(false);
            if (fetched.IsErr)
            {
                ImageFetcherLog.ImageFetchFailed(_log, fetch.Url.ToString(), fetched.Error.Message);
                return new MediaFetchResult.NetworkError();
            }

            await using var response = fetched.Value;
            if (response.Status is < 200 or >= 400)
            {
                ImageFetcherLog.ImageFetchHttpError(_log, response.Status, fetch.Url.ToString());
                return new MediaFetchResult.NetworkError();
            }

            if (response.Body is not { } body)
            {
                return new MediaFetchResult.Unsupported();
            }

            if (response.Type == ResponseType.Opaque)
            {
                load.MarkOpaque();
            }

            var buffer = new byte[MediaReadBytes];
            var read = await body.ReadAtLeastAsync(buffer, 12, throwOnEndOfStream: false, ct).ConfigureAwait(false);
            const long maxSamples = MaxDecodedMediaBytes / sizeof(float);
            if (WavDecoder.IsWav(buffer.AsSpan(0, read)))
            {
                var ranges = new MediaRangeFetch(_sharedHttp, range => SubresourceRequest(fetch.Url, fetch.Cors, referrer, metadata, "*/*", range),
                    load, maxSamples);
                return await ranges.RunAsync(response, buffer, read, ct).ConfigureAwait(false);
            }

            if (AviDemuxer.IsAvi(buffer.AsSpan(0, read)))
            {
                return await StreamAviAsync(body, buffer, read, response.Type != ResponseType.Opaque, load, ct).ConfigureAwait(false);
            }

            if (ContainerMediaDecoder.Recognizes(buffer.AsSpan(0, read)) && response.Status == 200
                && int.TryParse(response.Headers.GetFirst("Content-Length"), System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out var length) && length > read && length <= _limits.MaxResponseBytes
                && response.Headers.GetFirst("Content-Encoding") is null)
            {
                async Task<NetworkResponse?> FetchRange(string range, CancellationToken token)
                {
                    var part = SubresourceRequest(fetch.Url, fetch.Cors, referrer, metadata, "*/*", range);
                    var result = await _sharedHttp.FetchSubresourceStreamAsync(part, token).ConfigureAwait(false);
                    return result.IsErr ? null : result.Value;
                }

                await using var source = new ContainerByteSource(response, buffer, read, length, FetchRange);
                var sameOrigin = response.Type != ResponseType.Opaque;
                var playback = await load.PlayAsync(source, sameOrigin, ct).ConfigureAwait(false);
                if (playback is not MediaFetchResult.Unsupported || load.HasData || !buffer.AsSpan(4, 4).SequenceEqual("ftyp"u8))
                {
                    return playback;
                }

                // Clear Key needs the complete sample encryption table before opening the clear tracks.
                var file = new byte[length];
                for (var offset = 0; offset < length;)
                {
                    var count = await source.ReadAtAsync(offset, file.AsMemory(offset), ct).ConfigureAwait(false);
                    if (count == 0)
                    {
                        return new MediaFetchResult.NetworkError();
                    }

                    offset += count;
                }

                return await load.DecodeAsync(file, sameOrigin, ct).ConfigureAwait(false);
            }

            if (read is >= 12 and < SniffBytes)
            {
                read += await body.ReadAtLeastAsync(buffer.AsMemory(read), SniffBytes - read, throwOnEndOfStream: false, ct).ConfigureAwait(false);
            }

            if (Mp3Decoder.IsMp3(buffer.AsSpan(0, read)))
            {
                return await StreamMp3Async(body, buffer, read, new Mp3StreamDecoder(maxSamples), load, ct).ConfigureAwait(false);
            }

            return await BufferMediaAsync(body, buffer, read, response.Type != ResponseType.Opaque, load, ct).ConfigureAwait(false);
        }
        catch (IOException ex)
        {
            ImageFetcherLog.ImageFetchFailed(_log, fetch.Url.ToString(), ex.Message);
            return new MediaFetchResult.NetworkError();
        }
    }

    private static async Task<MediaFetchResult> StreamMp3Async(Stream body, byte[] buffer, int length, Mp3StreamDecoder decoder,
        MediaLoad load, CancellationToken ct)
    {
        long frame = 0;
        try
        {
            while (length > 0)
            {
                if (decoder.Append(buffer.AsSpan(0, length)) is { } audio)
                {
                    load.Add(frame, audio, decoder.TotalFrames);
                    frame += audio.FrameCount;
                }

                length = await body.ReadAsync(buffer, ct).ConfigureAwait(false);
            }

            if (decoder.Complete() is { } tail)
            {
                load.Add(frame, tail, decoder.TotalFrames);
            }
        }
        catch (MediaDecodeException)
        {
            return new MediaFetchResult.Unsupported();
        }

        return load.HasData ? new MediaFetchResult.Completed() : new MediaFetchResult.Unsupported();
    }

    // Parses each read's new AVI chunks and queues the frames once the first one decodes. A file with an audio
    // stream, or one whose first frame never arrives, decodes whole at the end instead.
    private async Task<MediaFetchResult> StreamAviAsync(Stream body, byte[] buffer, int length, bool corsSameOrigin, MediaLoad load,
        CancellationToken ct)
    {
        // The RIFF size sizes the buffer. A buffer that grows doubles, and queued frames keep slicing the old one.
        var declared = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(4)) + 8L;
        var file = new byte[Math.Clamp(declared, length, Math.Min(_limits.MaxResponseBytes, Array.MaxLength))];
        var size = 0;
        var reader = new MotionJpegReader();
        var queued = 0;
        var whole = false;
        while (length > 0)
        {
            if (size + (long)length > _limits.MaxResponseBytes)
            {
                return new MediaFetchResult.NetworkError();
            }

            if (size + length > file.Length)
            {
                Array.Resize(ref file, (int)Math.Min(Math.Max(file.Length * 2L, size + length), Array.MaxLength));
            }

            buffer.AsSpan(0, length).CopyTo(file.AsSpan(size));
            size += length;
            if (!whole)
            {
                try
                {
                    reader.Read(file.AsMemory(0, size));
                }
                catch (MediaDecodeException) when (queued == 0)
                {
                    whole = true;
                }
                catch (MediaDecodeException)
                {
                    return new MediaFetchResult.Unsupported();
                }

                if (!whole && queued == 0 && reader.HasAudio)
                {
                    whole = true;
                }
                else if (!whole && reader.FrameCount > queued)
                {
                    DecodedImage? first = null;
                    if (queued == 0
                        && ((long)reader.Width * reader.Height * 4 > MaxDecodedMediaBytes || (first = DecodeVideoFrame(reader.Frame(0))) is null))
                    {
                        return new MediaFetchResult.Unsupported();
                    }

                    queued = reader.FrameCount;
                    load.AddVideo(reader, queued, first, corsSameOrigin);
                }
            }

            length = await body.ReadAsync(buffer, ct).ConfigureAwait(false);
        }

        return queued > 0 ? new MediaFetchResult.Completed() : DecodeMotionJpeg(file.AsSpan(0, size).ToArray(), corsSameOrigin);
    }

    // Reads the rest of a body after its first `length` bytes in `buffer`, then decodes it whole.
    private async Task<MediaFetchResult> BufferMediaAsync(Stream body, byte[] buffer, int length, bool corsSameOrigin, MediaLoad load, CancellationToken ct)
    {
        using var bytes = new MemoryStream();
        while (length > 0)
        {
            if (bytes.Length + length > _limits.MaxResponseBytes)
            {
                return new MediaFetchResult.NetworkError();
            }

            bytes.Write(buffer, 0, length);
            length = await body.ReadAsync(buffer, ct).ConfigureAwait(false);
        }

        return await load.DecodeAsync(bytes.ToArray(), corsSameOrigin, ct).ConfigureAwait(false);
    }

    /// <summary>Decodes a whole media resource, sniffed by content. <paramref name="corsSameOrigin"/> is false for
    /// an opaque response.</summary>
    private static MediaFetchResult DecodeMedia(byte[] bytes, bool corsSameOrigin)
    {
        if (AviDemuxer.IsAvi(bytes))
        {
            return DecodeMotionJpeg(bytes, corsSameOrigin);
        }

        const long maxSamples = MaxDecodedMediaBytes / sizeof(float);
        try
        {
            DecodedAudio audio;
            if (WavDecoder.IsWav(bytes))
            {
                audio = WavDecoder.Decode(bytes, maxSamples);
            }
            else if (Mp3Decoder.IsMp3(bytes))
            {
                audio = Mp3Decoder.Decode(bytes, maxSamples);
            }
            else
            {
                return new MediaFetchResult.Unsupported();
            }

            return audio.FrameCount == 0
                ? new MediaFetchResult.Unsupported()
                : new MediaFetchResult.Loaded(new LoadedMedia(audio.Duration, corsSameOrigin) { Audio = audio });
        }
        catch (MediaDecodeException)
        {
            return new MediaFetchResult.Unsupported();
        }
    }

    // The first frame gives the natural size and must decode. Later frames decode when shown.
    private static MediaFetchResult DecodeMotionJpeg(byte[] bytes, bool corsSameOrigin)
    {
        try
        {
            var track = AviDemuxer.DemuxMotionJpeg(bytes);

            // One decoded frame is held at a time.
            if ((long)track.Width * track.Height * 4 > MaxDecodedMediaBytes)
            {
                return new MediaFetchResult.Unsupported();
            }

            var video = new DecodedVideo(track.Frames.Count, track.FrameDuration, corsSameOrigin, index => DecodeVideoFrame(track.Frames[index]));
            var audio = DecodeAviAudio(track);
            return video.FrameAt(0) is { } first
                ? new MediaFetchResult.Loaded(new LoadedMedia(Math.Max(video.Duration, audio?.Duration ?? 0), corsSameOrigin)
                {
                    Audio = audio,
                    Video = video,
                    VideoWidth = first.IntrinsicWidth,
                    VideoHeight = first.IntrinsicHeight,
                })
                : new MediaFetchResult.Unsupported();
        }
        catch (MediaDecodeException)
        {
            return new MediaFetchResult.Unsupported();
        }
    }

    // An audio stream that does not decode leaves the video to play without sound.
    private static DecodedAudio? DecodeAviAudio(MotionJpegTrack track)
    {
        if (track.AudioFormat.IsEmpty)
        {
            return null;
        }

        try
        {
            var audio = AviDemuxer.DecodeAudio(track, MaxDecodedMediaBytes / sizeof(float));
            return audio.FrameCount > 0 ? audio : null;
        }
        catch (MediaDecodeException)
        {
            return null;
        }
    }

    internal static DecodedImage? DecodeVideoFrame(ReadOnlyMemory<byte> frame)
    {
        // Only JPEG frames decode, so a frame of another image format is not shown.
        if (frame.Span is not [0xFF, 0xD8, ..])
        {
            return null;
        }

        try
        {
            return RasterImageDecoder.Decode(AviDemuxer.CompleteJpeg(frame));
        }
        catch (ImageDecodeException)
        {
            return null;
        }
    }

    /// <summary>
    /// The decoded audio or demuxed video that a streaming media fetch hands from its fetch thread to the page
    /// thread, the element resource that the page thread grows from it, and the seek requests that go back to the
    /// fetch thread.
    /// </summary>
    internal sealed class MediaLoad(MediaFetch fetch, CancellationTokenSource cancel, Action? signal)
    {
        private readonly ConcurrentQueue<(long StartFrame, DecodedAudio Audio, bool Opaque)> _chunks = new();
        private readonly Lock _lock = new();
        private TaskCompletionSource _arrived = NewSignal();
        // Set before the first chunk is queued and read after it is taken, so the queue orders the two.
        private long? _declaredFrames;
        private volatile bool _hasData;
        // Fetch thread only: a response of this load was opaque. Each chunk carries it, so the page thread taints
        // the resource no later than the first audio from that response.
        private bool _opaque;
        private bool _ended;
        private long? _requestedFrame;
        private CancellationTokenSource? _segment;
        private bool _linearOnly;
        private PendingVideo? _video;
        private volatile HtmlMediaElements.ClearKeyLoad? _keys;
        private volatile ContainerPlayback? _playback;

        private void Signal()
        {
            Volatile.Read(ref _arrived).TrySetResult();
            signal?.Invoke();
        }

        public async Task<MediaFetchResult> PlayAsync(IRandomAccessByteSource source, bool corsSameOrigin, CancellationToken ct)
        {
            try
            {
                await using var player = await ContainerMediaDecoder.OpenAsync(source, ct).ConfigureAwait(false);
                _playback = new ContainerPlayback(corsSameOrigin, player.AudioStream is not null, () =>
                {
                    _hasData = true;
                    Signal();
                }, CancelFetch);
                await _playback.RunAsync(player, ct).ConfigureAwait(false);
                return new MediaFetchResult.Completed();
            }
            catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException or NotSupportedException or InvalidOperationException
                or ArgumentException or ArithmeticException or FormatException or MediaDecodeException)
            {
                return new MediaFetchResult.Unsupported();
            }
        }

        public async Task<MediaFetchResult> DecodeAsync(byte[] bytes, bool corsSameOrigin, CancellationToken ct)
        {
            if (bytes.Length >= 8 && bytes.AsSpan(4, 4).SequenceEqual("ftyp"u8))
            {
                _keys = new HtmlMediaElements.ClearKeyLoad(fetch, Signal);
                if (await _keys.PrepareAsync(bytes, corsSameOrigin, ct).ConfigureAwait(false) is not { } clear)
                {
                    return new MediaFetchResult.Unsupported();
                }

                bytes = clear;
            }

            if (!ContainerMediaDecoder.Recognizes(bytes))
            {
                return DecodeMedia(bytes, corsSameOrigin);
            }

            await using var source = new RandomAccessStreamByteSource(new MemoryStream(bytes, writable: false));
            return await PlayAsync(source, corsSameOrigin, ct).ConfigureAwait(false);
        }

        /// <summary>True once the fetch has queued decoded audio or video frames. Any thread.</summary>
        public bool HasData => _hasData;

        /// <summary>The resource on the page thread, or null before the first audio arrives.</summary>
        public StreamingMedia? Resource { get; private set; }

        /// <summary>The video resource on the page thread, or null before the first frame arrives.</summary>
        public StreamingVideo? VideoResource { get; private set; }

        /// <summary>True when the resource is attached and no data waits, so the fetch holds up nothing.</summary>
        public bool IsSettled => (Resource is not null || VideoResource is not null || _keys?.Waiting == true || _playback?.HasMetadata == true) && !HasQueued;

        public bool HasQueued => !_chunks.IsEmpty || Volatile.Read(ref _video) is not null || _keys?.HasQueued == true || _playback?.HasQueued == true;

        /// <summary>Completes when the fetch next queues audio.</summary>
        public Task Arrived => Volatile.Read(ref _arrived).Task;

        /// <summary>Fetch thread: queues decoded audio that starts at <paramref name="startFrame"/> and overlaps no
        /// audio queued before.</summary>
        public void Add(long startFrame, DecodedAudio audio, long? declaredFrames)
        {
            _declaredFrames ??= declaredFrames;
            _hasData = true;
            _chunks.Enqueue((startFrame, audio, _opaque));
            Volatile.Read(ref _arrived).TrySetResult();
            signal?.Invoke();
        }

        /// <summary>Fetch thread: a response of this load is opaque. The resource stays tainted from its next
        /// audio on.</summary>
        public void MarkOpaque() => _opaque = true;

        /// <summary>Fetch thread: queues the first <paramref name="frameCount"/> frames of <paramref name="reader"/>,
        /// which replace any count queued before. <paramref name="first"/> is the decoded first frame of the first
        /// call, and null after it.</summary>
        public void AddVideo(MotionJpegReader reader, int frameCount, DecodedImage? first, bool corsSameOrigin)
        {
            _hasData = true;
            var previous = Volatile.Read(ref _video);
            Volatile.Write(ref _video, new PendingVideo(reader, frameCount, first ?? previous?.First, corsSameOrigin));
            Volatile.Read(ref _arrived).TrySetResult();
            signal?.Invoke();
        }

        /// <summary>Page thread: the fetch ended with all its data.</summary>
        public void Complete()
        {
            Resource?.Complete();
            VideoResource?.Complete();
        }

        /// <summary>Fetch thread: starts reading a part of the resource. A seek request cancels the returned
        /// source, also one that arrived before this call.</summary>
        public CancellationTokenSource BeginSegment(CancellationToken ct)
        {
            var segment = CancellationTokenSource.CreateLinkedTokenSource(ct);
            lock (_lock)
            {
                _segment = segment;
                if (_requestedFrame is not null && !_linearOnly)
                {
                    segment.Cancel();
                }
            }

            return segment;
        }

        /// <summary>Fetch thread: the part that <see cref="BeginSegment"/> started has ended.</summary>
        public void EndSegment(CancellationTokenSource segment)
        {
            lock (_lock)
            {
                if (ReferenceEquals(_segment, segment))
                {
                    _segment = null;
                }
            }

            segment.Dispose();
        }

        /// <summary>Fetch thread: takes the frame of the latest seek request, if any.</summary>
        public bool TakeRequest(out long frame)
        {
            lock (_lock)
            {
                frame = _requestedFrame ?? 0;
                var requested = _requestedFrame is not null;
                _requestedFrame = null;
                return requested;
            }
        }

        /// <summary>Fetch thread: the server ignores ranges, so seeks wait for the download instead of
        /// restarting it.</summary>
        public void ReadLinearly()
        {
            lock (_lock)
            {
                _linearOnly = true;
            }
        }

        /// <summary>Page thread: moves the queued audio into the element's resource. Returns true when it moved
        /// any.</summary>
        public bool Drain()
        {
            Volatile.Write(ref _arrived, NewSignal());
            var moved = _keys?.Pump() == true;
            if (_playback is { } playback)
            {
                var attached = playback.HasMetadata;
                if (playback.Drain(attached ? HtmlMediaElements.CurrentTime(fetch.Element) : 0))
                {
                    if (!attached)
                    {
                        HtmlMediaElements.AttachResource(fetch, playback);
                    }

                    if (!ReferenceEquals(HtmlMediaElements.MediaOf(fetch.Element), playback))
                    {
                        CancelFetch();
                    }
                    else if (attached)
                    {
                        HtmlMediaElements.ResourceChanged(fetch.Element);
                    }

                    return true;
                }
            }

            while (_chunks.TryDequeue(out var chunk))
            {
                moved = true;
                if (Resource is { } resource)
                {
                    resource.Append(chunk.StartFrame, chunk.Audio, chunk.Opaque);
                    continue;
                }

                Resource = new StreamingMedia(chunk.Audio.SampleRate, chunk.Audio.Channels, _declaredFrames, CancelFetch, RequestFrame);
                Resource.Append(chunk.StartFrame, chunk.Audio, chunk.Opaque);
                HtmlMediaElements.AttachResource(fetch, Resource);
                if (!ReferenceEquals(HtmlMediaElements.MediaOf(fetch.Element), Resource))
                {
                    // A later load replaced this one, so its data has no reader.
                    CancelFetch();
                }
            }

            if (Interlocked.Exchange(ref _video, null) is { } video)
            {
                moved = true;
                if (VideoResource is { } resource)
                {
                    resource.Update(video.FrameCount);
                }
                else
                {
                    VideoResource = new StreamingVideo(video.Reader, video.FrameCount, video.First!, video.CorsSameOrigin, DecodeVideoFrame,
                        CancelFetch);
                    HtmlMediaElements.AttachResource(fetch, VideoResource);
                    if (!ReferenceEquals(HtmlMediaElements.MediaOf(fetch.Element), VideoResource))
                    {
                        CancelFetch();
                    }
                }
            }

            if (moved && (Resource is not null || VideoResource is not null))
            {
                HtmlMediaElements.ResourceChanged(fetch.Element);
            }

            return moved;
        }

        /// <summary>Page thread: the fetch task ended.</summary>
        public void End()
        {
            _ended = true;
            cancel.Dispose();
        }

        private void CancelFetch()
        {
            if (!_ended)
            {
                cancel.Cancel();
            }
        }

        // Page thread: the element seeks outside the buffered data. The fetch reads from there next.
        private void RequestFrame(long frame)
        {
            lock (_lock)
            {
                _requestedFrame = frame;
                if (!_linearOnly && !_ended)
                {
                    _segment?.Cancel();
                }
            }

            signal?.Invoke();
        }

        private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

        private sealed record PendingVideo(MotionJpegReader Reader, int FrameCount, DecodedImage? First, bool CorsSameOrigin);
    }

    /// <summary>
    /// Fetches a WAV resource in parts. The first response reads from the start. A seek outside the buffered data
    /// ends the part being read and starts an HTTP range request at the seek position. When a part ends, the next
    /// one fills the first gap that remains. A server that answers a range request with the whole resource makes
    /// the fetch read that response to its end instead.
    /// </summary>
    private sealed class MediaRangeFetch(StarlingHttpClient http, Func<string?, NetworkRequest> request, MediaLoad load, long maxSamples)
    {
        // The frames this fetch has queued, ordered and merged where they touch.
        private readonly List<(long Start, long End)> _have = [];
        private long _delivered;
        private long? _declaredFrames;

        public async Task<MediaFetchResult> RunAsync(NetworkResponse first, byte[] buffer, int length, CancellationToken ct)
        {
            var header = new WavStreamDecoder(maxSamples);
            try
            {
                var segment = load.BeginSegment(ct);
                try
                {
                    await ReadAsync(first.Body!, header, 0, buffer, length, segment.Token).ConfigureAwait(false);
                    header.Complete();
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    // A seek moved the fetch elsewhere.
                    await first.DisposeAsync().ConfigureAwait(false);
                }
                finally
                {
                    load.EndSegment(segment);
                }

                if (header.TotalFrames is { } frames && header.FrameBytes > 0)
                {
                    await FillAsync(header, frames, buffer, ct).ConfigureAwait(false);
                    if (FirstGap(0, frames) is not null)
                    {
                        return new MediaFetchResult.NetworkError();
                    }
                }
                else
                {
                    load.ReadLinearly();
                }
            }
            catch (MediaDecodeException)
            {
                return new MediaFetchResult.Unsupported();
            }

            return load.HasData ? new MediaFetchResult.Completed() : new MediaFetchResult.Unsupported();
        }

        // Reads the requested and missing parts until every frame has arrived, a part fails or delivers nothing, or
        // the server ignores ranges.
        private async Task FillAsync(WavStreamDecoder header, long frames, byte[] buffer, CancellationToken ct)
        {
            while (true)
            {
                var from = load.TakeRequest(out var requested) ? Math.Clamp(requested, 0, frames) : 0;
                if (FirstGap(from, frames) is not var (start, end))
                {
                    return;
                }

                var firstByte = header.DataOffset + (start * header.FrameBytes);
                var lastByte = header.DataOffset + (end * header.FrameBytes) - 1;
                var segment = load.BeginSegment(ct);
                NetworkResponse? response = null;
                try
                {
                    var fetched = await http.FetchSubresourceStreamAsync(request($"bytes={firstByte}-{lastByte}"), segment.Token)
                        .ConfigureAwait(false);
                    if (fetched.IsErr || fetched.Value.Body is not { } body)
                    {
                        return;
                    }

                    response = fetched.Value;
                    if (response.Type == ResponseType.Opaque)
                    {
                        load.MarkOpaque();
                    }

                    if (response.Status == 206 && StartsAt(response, firstByte))
                    {
                        var before = _delivered;
                        var decoder = header.Resume(start, maxSamples);
                        await ReadAsync(body, decoder, start, buffer, 0, segment.Token).ConfigureAwait(false);
                        if (_delivered == before)
                        {
                            return;
                        }

                        continue;
                    }

                    if (response.Status == 200)
                    {
                        // The whole resource: decode it from its start. Frames that arrived before are skipped.
                        load.ReadLinearly();
                        var whole = new WavStreamDecoder(maxSamples);
                        await ReadAsync(body, whole, 0, buffer, 0, ct).ConfigureAwait(false);
                        whole.Complete();
                    }

                    return;
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    // A seek moved the fetch elsewhere.
                }
                finally
                {
                    if (response is not null)
                    {
                        await response.DisposeAsync().ConfigureAwait(false);
                    }

                    load.EndSegment(segment);
                }
            }
        }

        // A range response without a readable Content-Range, as a CORS response hides it, is trusted.
        private static bool StartsAt(NetworkResponse response, long firstByte)
            => response.Headers.GetFirst("Content-Range") is not { } range
                || range.StartsWith($"bytes {firstByte}-", StringComparison.OrdinalIgnoreCase);

        // Decodes a body into the queue from `frame`, from its first `length` bytes in `buffer`. Cancelling `token`
        // also closes the body, so a read that waits on the network ends.
        private async Task ReadAsync(Stream body, WavStreamDecoder decoder, long frame, byte[] buffer, int length, CancellationToken token)
        {
            using var close = token.Register(static stream => ((Stream)stream!).Dispose(), body);
            try
            {
                while (true)
                {
                    if (length > 0 && decoder.Append(buffer.AsSpan(0, length)) is { } audio)
                    {
                        _declaredFrames ??= decoder.TotalFrames;
                        Deliver(frame, audio);
                        frame += audio.FrameCount;
                    }

                    length = await body.ReadAsync(buffer, token).ConfigureAwait(false);
                    if (length == 0)
                    {
                        return;
                    }
                }
            }
            catch (Exception ex) when (token.IsCancellationRequested && ex is IOException or ObjectDisposedException)
            {
                throw new OperationCanceledException(token);
            }
        }

        // Queues the frames of `audio` that have not arrived before.
        private void Deliver(long frame, DecodedAudio audio)
        {
            var end = frame + audio.FrameCount;
            var at = frame;
            while (at < end)
            {
                if (Covering(at) is { } covered)
                {
                    at = Math.Min(end, covered.End);
                    continue;
                }

                var pieceEnd = Math.Min(end, NextStart(at) ?? end);
                var piece = at == frame && pieceEnd == end ? audio : Slice(audio, at - frame, pieceEnd - at);
                load.Add(at, piece, _declaredFrames);
                AddHave(at, pieceEnd);
                _delivered += pieceEnd - at;
                at = pieceEnd;
            }
        }

        private static DecodedAudio Slice(DecodedAudio audio, long offset, long frames)
        {
            var channels = audio.Channels;
            return new DecodedAudio(audio.SampleRate, channels,
                audio.Samples.Slice((int)(offset * channels), (int)(frames * channels)).ToArray());
        }

        // The first unbuffered frame range at or after `from`, wrapping to the start, or null when all arrived.
        private (long Start, long End)? FirstGap(long from, long frames)
        {
            foreach (var origin in (ReadOnlySpan<long>)[from, 0])
            {
                var at = origin;
                while (at < frames && Covering(at) is { } covered)
                {
                    at = covered.End;
                }

                if (at < frames)
                {
                    return (at, Math.Min(frames, NextStart(at) ?? frames));
                }
            }

            return null;
        }

        private (long Start, long End)? Covering(long frame)
        {
            foreach (var range in _have)
            {
                if (frame >= range.Start && frame < range.End)
                {
                    return range;
                }
            }

            return null;
        }

        private long? NextStart(long frame)
        {
            foreach (var range in _have)
            {
                if (range.Start > frame)
                {
                    return range.Start;
                }
            }

            return null;
        }

        private void AddHave(long start, long end)
        {
            var at = 0;
            while (at < _have.Count && _have[at].End < start)
            {
                at++;
            }

            while (at < _have.Count && _have[at].Start <= end)
            {
                start = Math.Min(start, _have[at].Start);
                end = Math.Max(end, _have[at].End);
                _have.RemoveAt(at);
            }

            _have.Insert(at, (start, end));
        }
    }

    /// <summary>
    /// The media element loads of one document: fetches the resources that resource selection picks, completes
    /// them on the thread that runs script, and runs the media element tasks.
    /// </summary>
    internal sealed class LiveMedia
    {
        private readonly ImageFetcher _owner;
        private readonly Document _document;
        private readonly Action? _workQueued;
        private readonly List<(MediaFetch Fetch, Task<MediaFetchResult> Load, MediaLoad Stream)> _inFlight = [];
        private readonly List<(TrackFetch Fetch, Task<byte[]?> Load)> _trackFetches = [];
        private bool _detached;

        public LiveMedia(ImageFetcher owner, Document document, Action? workQueued)
        {
            _owner = owner;
            _document = document;
            _workQueued = workQueued;
            HtmlMediaElements.Attach(document, attach: true, workQueued);
        }

        /// <summary>True while a media fetch has not delivered its first data, decoded audio waits, or a media
        /// task waits. A stream that plays while it loads does not count.</summary>
        public bool HasPendingWork => !_detached && (HasUnsettledFetch() || _trackFetches.Count > 0 || HtmlMediaElements.HasWork(_document));

        /// <summary>True while a fetch still streams to an element that has not reached
        /// <c>HAVE_ENOUGH_DATA</c>, so its <c>canplaythrough</c> is still to come. It no longer delays
        /// <c>load</c>.</summary>
        public bool HasStreamBelowPlayThrough
        {
            get
            {
                if (_detached)
                {
                    return false;
                }

                foreach (var (fetch, load, _) in _inFlight)
                {
                    if (!load.IsCompleted && HtmlMediaElements.ReadyState(fetch.Element) < HtmlMediaElements.HaveEnoughData)
                    {
                        return true;
                    }
                }

                return false;
            }
        }

        /// <summary>True when the next <see cref="Pump"/> would run media work.</summary>
        public bool HasWorkToStart => !_detached && (HasQueuedAudio() || HtmlMediaElements.HasWork(_document));

        /// <summary>Completes the finished fetches, moves streamed audio into its resources and runs the media
        /// tasks. Returns true when it did any work.</summary>
        public bool Pump(Action<Element, string> fire)
        {
            if (_detached)
            {
                return false;
            }

            var changed = HtmlMediaElements.Pump(_document, ResolveUrl, Start, fire);
            changed |= PumpTracks(fire);
            for (var i = 0; i < _inFlight.Count;)
            {
                var (fetch, load, stream) = _inFlight[i];
                changed |= stream.Drain();
                if (!load.IsCompleted)
                {
                    i++;
                    continue;
                }

                // Audio queued just before the fetch ended.
                stream.Drain();
                stream.End();
                _inFlight.RemoveAt(i);
                if (load.IsCanceled)
                {
                    HtmlMediaElements.Abort(fetch);
                }
                else
                {
                    var result = load.IsCompletedSuccessfully ? load.Result : new MediaFetchResult.NetworkError();
                    if (result is MediaFetchResult.Completed)
                    {
                        stream.Complete();
                    }

                    HtmlMediaElements.Finish(fetch, result);
                }

                changed = true;
                HtmlMediaElements.Pump(_document, ResolveUrl, Start, fire);
            }

            if (changed)
            {
                HtmlMediaElements.Pump(_document, ResolveUrl, Start, fire);
            }

            return changed;
        }

        // Starts the WebVTT fetches that track elements asked for, and ends the finished ones.
        private bool PumpTracks(Action<Element, string> fire)
        {
            var changed = false;
            while (HtmlMediaElements.TakeTrackFetch(_document, out var fetch) && fetch is not null)
            {
                var load = _owner.FetchTrackAsync(fetch, _owner._liveScope.Token);
                PageLoop.SignalWhenDone(_workQueued, load);
                _trackFetches.Add((fetch, load));
                changed = true;
            }

            for (var i = 0; i < _trackFetches.Count;)
            {
                var (fetch, load) = _trackFetches[i];
                if (!load.IsCompleted)
                {
                    i++;
                    continue;
                }

                _trackFetches.RemoveAt(i);
                HtmlMediaElements.FinishTrack(fetch, load.IsCompletedSuccessfully ? load.Result : null);
                changed = true;
            }

            if (changed)
            {
                HtmlMediaElements.Pump(_document, ResolveUrl, Start, fire);
            }

            return changed;
        }

        /// <summary>Moves playback to the frame clock time <paramref name="nowMs"/>, then runs the media tasks.</summary>
        public bool Advance(double nowMs, Action<Element, string> fire)
            => !_detached && HtmlMediaElements.Advance(_document, nowMs) | Pump(fire);

        /// <summary>Completes when each fetch has ended, or, for a stream, has queued audio. A stream whose
        /// resource is attached is not waited for.</summary>
        public Task WhenFetchesSettle()
        {
            var pending = new PageLoop.PendingLoads();
            foreach (var (_, load, stream) in _inFlight)
            {
                if (stream.IsSettled || stream.HasQueued)
                {
                    continue;
                }

                pending.Add(Task.WhenAny(load, stream.Arrived));
            }

            foreach (var (_, load) in _trackFetches)
            {
                pending.Add(load);
            }

            return pending.WhenSettled();
        }

        public void Detach()
        {
            _detached = true;
            _inFlight.Clear();
            _trackFetches.Clear();
            HtmlMediaElements.Attach(_document, attach: false, null);
        }

        private bool HasUnsettledFetch()
        {
            foreach (var (_, _, stream) in _inFlight)
            {
                if (!stream.IsSettled)
                {
                    return true;
                }
            }

            return false;
        }

        private bool HasQueuedAudio()
        {
            foreach (var (_, _, stream) in _inFlight)
            {
                if (stream.HasQueued)
                {
                    return true;
                }
            }

            return false;
        }

        private void Start(MediaFetch fetch)
        {
            // Media Source Extensions §3.15.1: a MediaSource object URL attaches the source in place of a fetch.
            if (fetch is MediaFetch.FromUrl { Url.IsBlob: true } url && _owner.BlobUrls.ResolveMediaSource(url.Url) is MediaSource source)
            {
                HtmlMediaElements.AttachMediaSource(fetch, source);
                return;
            }

            var cancel = CancellationTokenSource.CreateLinkedTokenSource(_owner._liveScope.Token);
            var stream = new MediaLoad(fetch, cancel, _workQueued);
            var load = fetch switch
            {
                MediaFetch.FromUrl request => _owner.FetchMediaAsync(request, stream, cancel.Token),
                MediaFetch.FromBlob blob when blob.Bytes.Length > _owner._limits.MaxResponseBytes =>
                    Task.FromResult<MediaFetchResult>(new MediaFetchResult.NetworkError()),
                MediaFetch.FromBlob blob => Task.Run(() => stream.DecodeAsync(blob.Bytes.ToArray(), corsSameOrigin: true, cancel.Token), cancel.Token),
                _ => throw new InvalidOperationException(),
            };
            PageLoop.SignalWhenDone(_workQueued, load);
            _inFlight.Add((fetch, load, stream));
        }

        private StarlingUrl? ResolveUrl(string value) => _document.ResolveUrl(value.Trim());
    }
}
