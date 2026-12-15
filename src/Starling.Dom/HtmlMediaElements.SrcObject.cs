// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Common.Image;
using Starling.Dom.Media;

namespace Starling.Dom;

/// <summary>A live stream that a media element's <c>srcObject</c> holds, such as a <c>MediaStream</c>.</summary>
public interface IMediaStreamProvider
{
    /// <summary>Media Capture "active": at least one track has not ended.</summary>
    bool Active { get; }

    /// <summary>True while the stream has a video track that has not ended.</summary>
    bool HasVideoTrack { get; }

    /// <summary>True while at least one audio track is live, even if disabled or muted.</summary>
    bool HasLiveAudioTrack { get; }

    /// <summary>The size of the newest frame of the first live video track in pixels, or (0, 0) before the first
    /// frame. The element waits for it before it has metadata.</summary>
    (int Width, int Height) VideoSize { get; }

    int VideoTrackCount { get; }

    /// <summary>Read on the page thread. <c>Frame</c> is the track's newest frame while it is live, otherwise null.
    /// The caller must not dispose it.</summary>
    (string TrackId, string Label, DecodedImage? Frame) VideoTrackAt(int index);

    int AudioTrackCount { get; }

    /// <summary>Read on the page thread. A disabled or ended track still has an identity but no audible source.</summary>
    (string TrackId, string Label, StreamAudioInput? Input) AudioTrackAt(int index);
}

public static partial class HtmlMediaElements
{
    private static readonly ConditionalWeakTable<Element, object> AssignedProviders = [];

    internal sealed record MediaBlob(object Value, ReadOnlyMemory<byte> Bytes);

    internal static object? AssignedProvider(Element element) => AssignedProviders.TryGetValue(element, out var provider) ? provider : null;

    internal static void SetBlob(Element element, MediaBlob blob) => AssignSource(element, blob);

    /// <summary>
    /// HTML <c>srcObject</c> setter: assigns <paramref name="stream"/> as the media provider object, or removes it
    /// when null, then runs the media element load algorithm. While a stream is assigned, resource selection uses it
    /// instead of <c>src</c> and source children.
    /// </summary>
    public static void SetSrcObject(Element element, IMediaStreamProvider? stream) => AssignSource(element, stream);

    private static void AssignSource(Element element, object? provider)
    {
        ArgumentNullException.ThrowIfNull(element);
        if (AssignedProvider(element) is IMediaStreamProvider and IDisposable subscription && !ReferenceEquals(provider, subscription))
        {
            subscription.Dispose();
        }

        if (provider is null)
        {
            AssignedProviders.Remove(element);
        }
        else
        {
            AssignedProviders.AddOrUpdate(element, provider);
        }

        HtmlVideoFrames.BindStream(element, element.LocalName == "video" ? provider as IMediaStreamProvider : null);
        Load(element);
    }

    /// <summary>The stream assigned to <paramref name="element"/> gained or lost a frame, a track or its active state:
    /// updates the ready state, fires <c>resize</c> for a new frame size and ends playback once the stream is
    /// inactive.</summary>
    public static void NoteStreamChanged(Element element)
    {
        ArgumentNullException.ThrowIfNull(element);
        HtmlVideoFrames.NoteStreamFrame(element);
        if (!States.TryGetValue(element, out var state) || state.Media is not MediaStreamResource resource
            || HostOf(element) is not { } host)
        {
            return;
        }

        var hadMetadata = state.ReadyState >= HaveMetadata;
        if (hadMetadata)
        {
            SyncStreamAudioTracks(element, state, resource.Provider);
            SyncStreamVideoTracks(element, state, resource.Provider);
        }

        // HTML: the natural size is that of the selected track. It keeps the last frame's size while that track
        // has no frame.
        var size = !hadMetadata ? resource.Provider.VideoSize
            : SelectedStreamFrame(element, resource.Provider) is { } frame ? (frame.Width, frame.Height)
            : resource.ReportedSize;
        if (hadMetadata && size != resource.ReportedSize && size.Width > 0)
        {
            InvalidateMediaLayout(element);
            if (element.LocalName == "video")
            {
                Queue(host, element, "resize");
            }
        }

        resource.ReportedSize = size;
        UpdateReadiness(element, state, host);
        if (hadMetadata && !resource.Ended && !resource.Live)
        {
            EndStreamPlayback(element, state, host, resource);
        }
        else if (resource.Ended && resource.Live && (!state.Paused || element.HasAttribute("autoplay")))
        {
            resource.Ended = false;
            if (state.Paused)
            {
                state.Paused = false;
                Queue(host, element, "play");
                NotifyPlaying(element, state, host);
            }

            StartClock(element, state, host);
        }
    }

    // HTML resource selection in object mode: the provider is the resource, with no fetch.
    private static bool TrySelectStream(Element element, MediaState state, DocumentMedia host)
    {
        if (!AssignedProviders.TryGetValue(element, out var provider) || provider is not IMediaStreamProvider stream)
        {
            return false;
        }

        state.NetworkState = NetworkLoading;
        Queue(host, element, "loadstart");
        state.CurrentSrc = "";

        // Media Capture: a stream plays at rate 1 and never completes, so it cannot hold the document's load event.
        state.PlaybackRate = 1;
        state.DelaysLoad = false;
        var resource = new MediaStreamResource(stream, element.LocalName == "audio") { ReportedSize = stream.VideoSize };
        Attach(element, state, host, resource);
        state.NetworkState = NetworkIdle;
        return true;
    }

    private static bool HasStream(MediaState state) => state.Media is MediaStreamResource;

    // Media Capture §6: audio ends when the last live audio track ends, even if video continues.
    private static void EndStreamPlayback(Element element, MediaState state, DocumentMedia host, MediaStreamResource resource)
    {
        resource.Ended = true;
        state.Clock = null;
        host.Playing.Remove(element);
        Queue(host, element, "timeupdate");
        if (!state.Paused)
        {
            state.Paused = true;
            var promises = TakePendingPlay(state);
            host.Tasks.Enqueue(new MediaTask(element, "pause", () => Settle(promises, "AbortError")));
        }

        Queue(host, element, "ended");
    }

    // A potentially infinite timeline, readable from 0 to the position. It is not seekable, and buffered stays
    // empty for script; the internal range only lets the ready state reach HAVE_ENOUGH_DATA.
    private sealed class MediaStreamResource(IMediaStreamProvider provider, bool audioOnly) : MediaResource
    {
        private bool _hasMetadata;

        public IMediaStreamProvider Provider => provider;

        public (int Width, int Height) ReportedSize { get; set; }

        public bool Ended { get; set; }

        public bool Live => audioOnly ? provider.HasLiveAudioTrack : provider.Active;

        public override bool HasMetadata
            => _hasMetadata |= Live && (audioOnly || !provider.HasVideoTrack || provider.VideoSize.Width > 0);

        public override double Duration => double.PositiveInfinity;

        public override bool IsComplete => Ended;

        public override IReadOnlyList<(double Start, double End)> BufferedRanges
            => HasMetadata ? [(0, double.PositiveInfinity)] : [];

        public override IReadOnlyList<(double Start, double End)> SeekableRanges => [];

        public override IReadOnlyList<AudioSpan> AudioSpans => [];

        public override bool CorsSameOrigin => true;

        public override int VideoWidth => ReportedSize.Width;

        public override int VideoHeight => ReportedSize.Height;
    }
}
