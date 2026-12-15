// SPDX-License-Identifier: Apache-2.0
using Starling.Codecs;
using Starling.Common.Image;
using Starling.Common.Media;
using Starling.Dom;
using Starling.Dom.Media;
using Starling.Net;
using Starling.Net.Csp;
using Starling.Paint;
using StarlingUrl = global::Starling.Url.Url;

namespace Starling.Engine;

internal sealed partial class ImageFetcher
{
    private static readonly RequestMetadata AudioRequest = RequestMetadata.ScriptApi(RequestDestination.Audio);
    private static readonly RequestMetadata VideoRequest = RequestMetadata.ScriptApi(RequestDestination.Video);

    // Decoded samples a single resource may hold, as 32-bit floats.
    private const long MaxDecodedMediaBytes = 256L * 1024 * 1024;

    private BlobUrlStore BlobUrls => (_sharedHttp ??= _httpFactory()).BlobUrls;

    private async Task<MediaFetchResult> FetchMediaAsync(MediaFetch fetch, CancellationToken ct)
    {
        var metadata = fetch.Element.LocalName == "video" ? VideoRequest : AudioRequest;
        (byte[] Bytes, bool CorsSameOrigin, StarlingUrl ResponseUrl)? body;
        try
        {
            body = await ReadAsync(fetch.Url, fetch.Cors, Js.Hosting.DocumentReferrers.ForElement(fetch.Element), metadata, "*/*", ct)
                .ConfigureAwait(false);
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

        return await Task.Run(() => DecodeMedia(response.Bytes, response.CorsSameOrigin), ct).ConfigureAwait(false);
    }

    /// <summary>Decodes a whole media resource, sniffed by content. <paramref name="corsSameOrigin"/> is false for
    /// an opaque response.</summary>
    internal static MediaFetchResult DecodeMedia(byte[] bytes, bool corsSameOrigin)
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
                : new MediaFetchResult.Loaded(new LoadedMedia(audio.Duration) { Audio = audio });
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
                ? new MediaFetchResult.Loaded(new LoadedMedia(Math.Max(video.Duration, audio?.Duration ?? 0))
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

    private static DecodedImage? DecodeVideoFrame(ReadOnlyMemory<byte> frame)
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
    /// The media element loads of one document: fetches the resources that resource selection picks, completes
    /// them on the thread that runs script, and runs the media element tasks.
    /// </summary>
    internal sealed class LiveMedia
    {
        private readonly ImageFetcher _owner;
        private readonly Document _document;
        private readonly Action? _workQueued;
        private readonly List<(MediaFetch Fetch, Task<MediaFetchResult> Load)> _inFlight = [];
        private bool _detached;

        public LiveMedia(ImageFetcher owner, Document document, Action? workQueued)
        {
            _owner = owner;
            _document = document;
            _workQueued = workQueued;
            HtmlMediaElements.Attach(document, attach: true, workQueued);
        }

        /// <summary>True while a media fetch is in flight or a media task waits.</summary>
        public bool HasPendingWork => !_detached && (_inFlight.Count > 0 || HtmlMediaElements.HasWork(_document));

        /// <summary>True when the next <see cref="Pump"/> would run media work.</summary>
        public bool HasWorkToStart => !_detached && HtmlMediaElements.HasWork(_document);

        /// <summary>Completes the finished fetches and runs the media tasks. Returns true when it did any work.</summary>
        public bool Pump(Action<Element, string> fire)
        {
            if (_detached)
            {
                return false;
            }

            var changed = HtmlMediaElements.Pump(_document, ResolveUrl, Start, fire);
            for (var i = 0; i < _inFlight.Count;)
            {
                var (fetch, load) = _inFlight[i];
                if (!load.IsCompleted)
                {
                    i++;
                    continue;
                }

                _inFlight.RemoveAt(i);
                if (load.IsCanceled)
                {
                    HtmlMediaElements.Abort(fetch);
                }
                else
                {
                    HtmlMediaElements.Finish(fetch, load.IsCompletedSuccessfully ? load.Result : new MediaFetchResult.NetworkError());
                }

                changed = true;
                HtmlMediaElements.Pump(_document, ResolveUrl, Start, fire);
            }

            return changed;
        }

        /// <summary>Moves playback to the frame clock time <paramref name="nowMs"/>, then runs the media tasks.</summary>
        public bool Advance(double nowMs, Action<Element, string> fire)
            => !_detached && HtmlMediaElements.Advance(_document, nowMs) | Pump(fire);

        public Task WhenFetchesSettle()
        {
            var pending = new PageLoop.PendingLoads();
            foreach (var (_, load) in _inFlight)
            {
                pending.Add(load);
            }

            return pending.WhenSettled();
        }

        public void Detach()
        {
            _detached = true;
            _inFlight.Clear();
            HtmlMediaElements.Attach(_document, attach: false, null);
        }

        private void Start(MediaFetch fetch)
        {
            // Media Source Extensions §3.15.1: a MediaSource object URL attaches the source in place of a fetch.
            if (fetch.Url.IsBlob && _owner.BlobUrls.ResolveMediaSource(fetch.Url) is MediaSource source)
            {
                HtmlMediaElements.AttachMediaSource(fetch, source);
                return;
            }

            var load = _owner.FetchMediaAsync(fetch, _owner._liveScope.Token);
            PageLoop.SignalWhenDone(_workQueued, load);
            _inFlight.Add((fetch, load));
        }

        private StarlingUrl? ResolveUrl(string value) => _document.ResolveUrl(value.Trim());
    }
}
