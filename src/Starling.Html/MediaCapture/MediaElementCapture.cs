// SPDX-License-Identifier: Apache-2.0
using Starling.Common.Image;
using Starling.Common.Media;
using Starling.Dom;
using Starling.Dom.Media;

namespace Starling.Html.MediaCapture;

// Media Capture from DOM Elements §3. Each capture follows track selection independently of
// script changes to the returned stream, including stop() and removeTrack().
internal sealed class MediaElementCapture(Element element, PixelScope pixels)
{
    private readonly MediaStream _stream = new([]);
    private readonly Dictionary<AudioTrack, AudioSource> _audio = [];
    private VideoSource? _video;

    internal static MediaStream Start(Element element, PixelScope pixels)
    {
        var capture = new MediaElementCapture(element, pixels);
        capture.Update(initial: true);
        HtmlMediaElements.ObservePlayback(element, () => capture.Update(initial: false));
        return capture._stream;
    }

    private void Update(bool initial)
    {
        if (_video is { } previous && previous.Selection != SelectedVideo(element))
        {
            _video = null;
            Remove(previous);
        }

        var tracks = HtmlMediaElements.AudioTracks(element);
        foreach (var (track, source) in _audio)
        {
            if (!track.Enabled || !tracks.Contains(track) || HtmlMediaElements.IsEnded(element))
            {
                _audio.Remove(track);
                Remove(source);
            }
            else
            {
                source.Refresh();
            }
        }

        if (HtmlMediaElements.ReadyState(element) >= HtmlMediaElements.HaveMetadata && !HtmlMediaElements.IsEnded(element)
            && MediaStreamElements.SrcObjectOf(element) is not MediaStream)
        {
            for (var i = 0; tracks.Item(i) is { } track; i++)
            {
                if (track.Enabled && !_audio.ContainsKey(track))
                {
                    var source = new AudioSource(element, pixels);
                    _audio.Add(track, source);
                    Add(source, initial);
                }
            }
        }

        if (_video is null && SelectedVideo(element) is { } selection)
        {
            _video = new VideoSource(element, selection, pixels);
            Add(_video, initial);
        }
        else
        {
            _video?.Refresh();
        }
    }

    private void Add(Source source, bool initial)
    {
        source.Refresh();
        _stream.AddTrack(source.Track);
        if (!initial)
        {
            _stream.DispatchEvent(new MediaStreamTrackEvent("addtrack", source.Track, default) { IsTrusted = true });
        }
    }

    private void Remove(Source source)
    {
        source.End();
        if (_stream.Tracks.Contains(source.Track))
        {
            _stream.RemoveTrack(source.Track);
            _stream.DispatchEvent(new MediaStreamTrackEvent("removetrack", source.Track, default) { IsTrusted = true });
        }
    }

    private static VideoTrack? SelectedVideo(Element element)
    {
        if (element.LocalName != "video" || HtmlMediaElements.ReadyState(element) < HtmlMediaElements.HaveMetadata
            || HtmlMediaElements.IsEnded(element))
        {
            return null;
        }

        return HtmlMediaElements.VideoTracks(element).SelectedTrack;
    }

    private abstract class Source
    {
        public abstract MediaStreamTrack Track { get; }
        public event Action? Ended;
        public event Action? Changed;

        public void End() => Ended?.Invoke();
        public void Refresh() => Changed?.Invoke();
    }

    private sealed class AudioSource : Source
    {
        public AudioSource(Element element, PixelScope pixels)
        {
            Capture = HtmlMediaElements.CaptureAudio(element, new AudioCaptureSource(48000, 2, 48000));
            Track = new AudioCaptureTrack(this, pixels, live: true);
        }

        public MediaElementAudioCapture Capture { get; }
        public override MediaStreamTrack Track { get; }
    }

    private sealed class AudioCaptureTrack : AudioMediaStreamTrack
    {
        private readonly AudioSource _source;
        private readonly PixelScope _pixels;

        public AudioCaptureTrack(AudioSource source, PixelScope pixels, bool live)
            : base("", source.Capture.Target, source.Capture.Element.OwnerDocument, pixels, live)
        {
            _source = source;
            _pixels = pixels;
            if (live)
            {
                source.Ended += EndBySource;
                source.Changed += Refresh;
            }
        }

        public override MediaTrackSettings Settings => new()
        {
            Kind = "audio",
            SampleRate = SampleRate,
            SampleSize = 32,
            ChannelCount = Channels,
        };

        private protected override MediaStreamTrack CloneFromSource(bool live) => new AudioCaptureTrack(_source, _pixels, live);

        private protected override void SourceStopped()
        {
            _source.Ended -= EndBySource;
            _source.Changed -= Refresh;
            base.SourceStopped();
            if (!_source.Capture.Target.InUse)
            {
                _source.Capture.Dispose();
            }
        }

        private void Refresh()
        {
            var media = _source.Capture.Element;
            if (HtmlMediaElements.IsPotentiallyPlaying(media) && !HtmlMediaElements.IsSeeking(media)
                && HtmlMediaElements.PlaybackRate(media) > 0 && HtmlMediaElements.MediaOf(media) is { CorsSameOrigin: true } resource)
            {
                var position = HtmlMediaElements.CurrentTime(media);
                foreach (var span in resource.AudioSpans)
                {
                    if (position >= span.Start && position < span.End)
                    {
                        SetMuted(false);
                        return;
                    }
                }
            }

            SetMuted(true);
        }

        private protected override void Paint(double nowMs)
        {
            base.Paint(nowMs);
            Refresh();
        }
    }

    private sealed class VideoSource : Source
    {
        public VideoSource(Element element, VideoTrack selection, PixelScope pixels)
        {
            Selection = selection;
            Track = new VideoCaptureTrack(element, this, pixels, live: true);
        }

        public VideoTrack Selection { get; }
        public override MediaStreamTrack Track { get; }
    }

    private sealed class VideoCaptureTrack : MediaStreamTrack
    {
        private readonly Element _element;
        private readonly VideoSource _source;
        private readonly PixelScope _pixels;
        private (ImageVersion Version, bool Enabled)? _previous;

        public VideoCaptureTrack(Element element, VideoSource source, PixelScope pixels, bool live)
            : base("video", "", element.OwnerDocument, pixels)
        {
            _element = element;
            _source = source;
            _pixels = pixels;
            if (live)
            {
                source.Ended += EndBySource;
                source.Changed += Refresh;
            }
        }

        public override MediaTrackSettings Settings => new()
        {
            Kind = "video",
            Width = (int)HtmlMediaElements.VideoWidth(_element),
            Height = (int)HtmlMediaElements.VideoHeight(_element),
        };

        private protected override MediaStreamTrack CloneFromSource(bool live) => new VideoCaptureTrack(_element, _source, _pixels, live);

        private protected override void SourceStopped()
        {
            _source.Ended -= EndBySource;
            _source.Changed -= Refresh;
            _previous = null;
        }

        private DecodedImage? Image()
        {
            if (!HtmlMediaElements.IsPotentiallyPlaying(_element) || HtmlMediaElements.IsSeeking(_element)
                || SelectedVideo(_element) != _source.Selection
                || MediaStreamElements.SrcObjectOf(_element) is MediaStream stream
                    && stream.GetTrackById(_source.Selection.VideoTrackId) is not { Enabled: true, Muted: false, ReadyState: MediaStreamTrackState.Live }
                || HtmlMediaElements.MediaOf(_element)?.Video is { } video && HtmlMediaElements.CurrentTime(_element) >= video.Duration)
            {
                return null;
            }

            return HtmlVideoFrames.CanvasImageOf(_element) is { OriginClean: true, Image: DecodedImage image } ? image : null;
        }

        private void Refresh() => SetMuted(Image() is null);

        private protected override void Paint(double nowMs)
        {
            Refresh();
            // A mute listener can stop the track, replace the source or seek.
            if (ReadyState == MediaStreamTrackState.Live && !Muted && Image() is { } image && (image.Version, Enabled) != _previous)
            {
                _previous = (image.Version, Enabled);
                AddFrame(image, nowMs);
            }
        }
    }
}
