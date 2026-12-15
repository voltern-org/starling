// SPDX-License-Identifier: Apache-2.0
using Starling.Common.Image;
using Starling.Dom;
using Starling.Dom.Media;

namespace Starling.Html.MediaCapture;

/// <summary>
/// HTML §4.8.11.2 <c>srcObject</c> of media elements: the media provider
/// object of each element, and the video a <see cref="MediaStream"/> provider
/// shows.
/// </summary>
public static class MediaStreamElements
{
    /// <summary>Follows the element's selected tracks across source changes and replay.</summary>
    public static MediaStream Capture(Element element, PixelScope pixels)
    {
        ArgumentNullException.ThrowIfNull(element);
        ArgumentNullException.ThrowIfNull(pixels);
        if (!HtmlMediaElements.IsMedia(element))
        {
            throw new ArgumentException("Capture requires a video or audio element.", nameof(element));
        }

        return MediaElementCapture.Start(element, pixels);
    }

    /// <summary>The element's media provider object. Null when none is set.</summary>
    public static object? SrcObjectOf(Element element) => HtmlMediaElements.AssignedProvider(element) switch
    {
        Provider provider => provider.Stream,
        HtmlMediaElements.MediaBlob blob => blob.Value,
        var source => source,
    };

    /// <summary>
    /// HTML <c>srcObject</c> setter: sets the element's media provider object,
    /// or clears it for null, then runs the media element load algorithm. A
    /// <see cref="MediaStream"/> becomes the element's resource, and its
    /// frames, track changes and track ends update the element on the script
    /// thread until another provider replaces it.
    /// </summary>
    public static void SetSrcObject(Element element, MediaStream? stream) =>
        HtmlMediaElements.SetSrcObject(element, stream is null ? null : new Provider(element, stream));

    /// <summary>The newest frame of the first live video track of
    /// <paramref name="stream"/> that has one. Null before its first frame.</summary>
    public static DecodedImage? CurrentVideoFrame(MediaStream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        foreach (var track in stream.Tracks)
        {
            if (track.Kind == "video" && track.ReadyState == MediaStreamTrackState.Live && track.Frame is { } frame)
            {
                return frame.Image;
            }
        }

        return null;
    }

    /// <summary>True when <paramref name="stream"/> has a live video track.</summary>
    public static bool HasVideoTrack(MediaStream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        return stream.Tracks.Any(static track => track.Kind == "video" && track.ReadyState == MediaStreamTrackState.Live);
    }

    // The element's view of its provider. For a stream, it is the resource
    // that HtmlMediaElements plays.
    private sealed class Provider : IMediaStreamProvider, IDisposable
    {
        private readonly Element _element;
        private readonly List<MediaStreamTrack> _watched = [];
        private readonly List<AudioMediaStreamTrack> _audio = [];
        private (int Width, int Height) _lastSize;

        public Provider(Element element, MediaStream stream)
        {
            _element = element;
            Stream = stream;
            Stream.TracksChanged += OnTracksChanged;
            Watch();
        }

        public MediaStream Stream { get; }

        public bool Active => Stream.Active;

        public bool HasVideoTrack => MediaStreamElements.HasVideoTrack(Stream);

        public bool HasLiveAudioTrack => _audio.Exists(static track => track.ReadyState == MediaStreamTrackState.Live);

        // The last frame keeps its size after its track ends, as videoWidth
        // describes the frame last shown.
        public (int Width, int Height) VideoSize
            => _lastSize = CurrentVideoFrame(Stream) is { } frame ? (frame.Width, frame.Height) : _lastSize;

        public int VideoTrackCount => VideoTracks().Count;

        public (string TrackId, string Label, DecodedImage? Frame) VideoTrackAt(int index)
        {
            var track = VideoTracks()[index];
            return (track.Id, track.Label, track.ReadyState == MediaStreamTrackState.Live ? track.Frame?.Image : null);
        }

        public int AudioTrackCount => _audio.Count;

        public (string TrackId, string Label, StreamAudioInput? Input) AudioTrackAt(int index)
        {
            var track = _audio[index];
            return (track.Id, track.Label, track.Input);
        }

        public void Dispose()
        {
            Stream.TracksChanged -= OnTracksChanged;
            Unwatch();
        }

        // The stream's video tracks in track set order, ended ones included, as the element lists them.
        private List<MediaStreamTrack> VideoTracks() => Stream.Tracks.Where(static track => track.Kind == "video").ToList();

        private void OnTracksChanged()
        {
            Watch();
            HtmlMediaElements.NoteStreamChanged(_element);
        }

        private void Unwatch()
        {
            foreach (var track in _watched)
            {
                track.FrameAdded -= OnFrame;
                track.SourceEnded -= OnEnded;
            }

            _watched.Clear();
            _audio.Clear();
        }

        private void Watch()
        {
            Unwatch();
            foreach (var track in Stream.Tracks)
            {
                track.FrameAdded += OnFrame;
                track.SourceEnded += OnEnded;
                _watched.Add(track);
                if (track is AudioMediaStreamTrack audio)
                {
                    _audio.Add(audio);
                }
            }
        }

        private void OnFrame(MediaStreamTrack track, VideoTrackFrame frame) => HtmlMediaElements.NoteStreamChanged(_element);

        private void OnEnded() => HtmlMediaElements.NoteStreamChanged(_element);
    }
}
