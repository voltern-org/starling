// SPDX-License-Identifier: Apache-2.0
using Starling.Dom.Media;

namespace Starling.Dom;

public static partial class HtmlMediaElements
{
    /// <summary>Media Source Extensions §3.15.1 attaching to a media element: the load that <paramref name="fetch"/>
    /// belongs to resolved its URL to <paramref name="source"/>. A source that is already attached fails the load
    /// as a resource that cannot be fetched. A fetch of an earlier load does nothing.</summary>
    public static void AttachMediaSource(MediaFetch fetch, MediaSource source)
    {
        ArgumentNullException.ThrowIfNull(fetch);
        ArgumentNullException.ThrowIfNull(source);
        if (!States.TryGetValue(fetch.Element, out var state) || state.Generation != fetch.Generation
            || state.NetworkState != NetworkLoading)
        {
            return;
        }

        if (!source.Attach(fetch.Element))
        {
            Finish(fetch, new MediaFetchResult.NetworkError());
            return;
        }

        AttachResource(fetch, new MediaSourceResource(source));
    }

    /// <summary>Media Source Extensions §3.15.6 duration change: fires <c>durationchange</c> once the element
    /// exposes a duration, and seeks to the new end when the position is past it.</summary>
    internal static void MediaSourceDurationChanged(Element element)
    {
        if (!States.TryGetValue(element, out var state) || state.Media is null || HostOf(element) is not { } host)
        {
            return;
        }

        if (state.ReadyState >= HaveMetadata)
        {
            Queue(host, element, "durationchange");
            if (state.Position > state.Media.Duration)
            {
                Seek(element, state, host, state.Media.Duration);
            }
        }

        UpdateReadiness(element, state, host);
    }

    /// <summary>Media Source Extensions §3.15.7 end of stream without an error: the resource is now complete. When
    /// playback already holds at the new end, the element reaches the end of the media resource, since the frame
    /// clock no longer moves it.</summary>
    internal static void MediaSourceEnded(Element element)
    {
        if (!States.TryGetValue(element, out var state) || state.Media is null || HostOf(element) is not { } host)
        {
            return;
        }

        UpdateReadiness(element, state, host);
        if (!state.Paused && state.PlaybackRate > 0 && state.ReadyState >= HaveMetadata && state.Position >= state.Media.Duration)
        {
            ReachEnd(element, state, host);
        }
    }

    /// <summary>Media Source Extensions §3.15.7 end of stream with an error. Before metadata the element runs the
    /// dedicated media source failure steps; after it, the steps for an interrupted connection or corrupted
    /// data.</summary>
    internal static void MediaSourceFailed(Element element, bool network)
    {
        if (!States.TryGetValue(element, out var state) || state.Media is null || HostOf(element) is not { } host)
        {
            return;
        }

        if (state.ReadyState == HaveNothing)
        {
            SourceFailed(element, state, host);
            return;
        }

        state.Error = network
            ? new MediaError(MediaError.MediaErrNetwork, "The media source ended with a network error.")
            : new MediaError(MediaError.MediaErrDecode, "The media source ended with a decode error.");
        state.NetworkState = NetworkIdle;
        state.DelaysLoad = false;
        Queue(host, element, "error");
    }
}
