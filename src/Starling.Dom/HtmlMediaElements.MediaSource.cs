// SPDX-License-Identifier: Apache-2.0
using Starling.Dom.Media;

namespace Starling.Dom;

public static partial class HtmlMediaElements
{
    /// <summary>Media Source Extensions §3.15.1 attaching to a media element: the load that <paramref name="fetch"/>
    /// belongs to resolved its URL to <paramref name="source"/>. A source that is already attached, or one constructed
    /// in a worker, fails the load as a resource that cannot be fetched. A fetch of an earlier load does nothing.</summary>
    public static void AttachMediaSource(MediaFetch fetch, MediaSource source)
    {
        ArgumentNullException.ThrowIfNull(fetch);
        ArgumentNullException.ThrowIfNull(source);
        if (!States.TryGetValue(fetch.Element, out var state) || state.Generation != fetch.Generation
            || state.NetworkState != NetworkLoading)
        {
            return;
        }

        if (source.InWorker)
        {
            Finish(fetch, new MediaFetchResult.NetworkError());
            return;
        }

        source.MarkEverAttached();
        if (source.Attach(fetch.Element, postToElement: null) is not { } resource)
        {
            Finish(fetch, new MediaFetchResult.NetworkError());
            return;
        }

        AttachResource(fetch, resource);
    }

    /// <summary>HTML <c>srcObject</c> setter for a <see cref="MediaSource"/> of this window: makes it the media
    /// provider object, then runs the media element load algorithm.</summary>
    public static void SetMediaSourceObject(Element element, MediaSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        AssignSource(element, source);
    }

    /// <summary>HTML <c>srcObject</c> setter for a <see cref="MediaSourceHandle"/>: Media Source Extensions §10.3
    /// marks the handle as assigned, which blocks its transfer, then the media element load algorithm runs.</summary>
    /// <param name="element">The media element.</param>
    /// <param name="handle">The handle, usually transferred from a dedicated worker.</param>
    /// <param name="postToElement">Queues a task on the element's event loop from any thread.</param>
    public static void SetMediaSourceObject(Element element, MediaSourceHandle handle, Action<Action> postToElement)
    {
        ArgumentNullException.ThrowIfNull(handle);
        ArgumentNullException.ThrowIfNull(postToElement);
        handle.AssignAsSrcObject(postToElement);
        AssignSource(element, handle);
    }

    // HTML resource selection in object mode with Media Source Extensions §3.15.1: the provider attaches with no fetch.
    private static bool TrySelectMediaSource(Element element, MediaState state, DocumentMedia host)
    {
        if (!AssignedProviders.TryGetValue(element, out var provider))
        {
            return false;
        }

        state.NetworkState = NetworkLoading;
        Queue(host, element, "loadstart");
        state.CurrentSrc = "";
        var resource = provider switch
        {
            // A handle attaches at most once ever, and never after a transfer took it away.
            MediaSourceHandle handle when !handle.Detached && handle.PostToElement is { } post && handle.Source.MarkEverAttached()
                => handle.Source.Attach(element, post),
            MediaSource source when !source.InWorker => MarkAndAttach(source, element),
            _ => null,
        };

        if (resource is null)
        {
            SourceFailed(element, state, host);
            return true;
        }

        state.DelaysLoad = false;
        Attach(element, state, host, resource);
        return true;

        static MediaSourceResource? MarkAndAttach(MediaSource source, Element element)
        {
            source.MarkEverAttached();
            return source.Attach(element, postToElement: null);
        }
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
            // A worker's element reads its latest published duration, which an earlier readiness update can have
            // announced already. Recording it keeps the readiness update below from announcing it again.
            if (!state.Media.Duration.Equals(state.KnownDuration))
            {
                state.KnownDuration = state.Media.Duration;
                Queue(host, element, "durationchange");
            }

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
