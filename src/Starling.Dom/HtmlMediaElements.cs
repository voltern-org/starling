// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Common.Media;
using Starling.Dom.Media;
using StarlingUrl = global::Starling.Url.Url;

namespace Starling.Dom;

/// <summary>HTML §4.8.11.1 <c>MediaError</c>.</summary>
public sealed class MediaError(ushort code, string message)
{
    public const ushort MediaErrAborted = 1;
    public const ushort MediaErrNetwork = 2;
    public const ushort MediaErrDecode = 3;
    public const ushort MediaErrSrcNotSupported = 4;

    public ushort Code { get; } = code;

    public string Message { get; } = message;
}

/// <summary>HTML §4.8.11.10 <c>TimeRanges</c>: ordered, disjoint ranges in seconds.</summary>
public sealed class TimeRanges(IReadOnlyList<(double Start, double End)> ranges)
{
    public int Length => ranges.Count;

    /// <summary>The start of range <paramref name="index"/> in seconds.</summary>
    /// <exception cref="DomException"><c>IndexSizeError</c> for an index at or past <see cref="Length"/>.</exception>
    public double Start(int index) => At(index).Start;

    /// <summary>The end of range <paramref name="index"/> in seconds.</summary>
    /// <exception cref="DomException"><c>IndexSizeError</c> for an index at or past <see cref="Length"/>.</exception>
    public double End(int index) => At(index).End;

    private (double Start, double End) At(int index) => (uint)index < (uint)ranges.Count
        ? ranges[index]
        : throw DomException.Create("IndexSizeError", "The index is not in the allowed range.");
}

/// <summary>A fetched and decoded media resource.</summary>
/// <param name="duration">The length in seconds.</param>
/// <param name="corsSameOrigin">False when the response was opaque.</param>
public sealed class LoadedMedia(double duration, bool corsSameOrigin) : MediaResource
{
    private readonly IReadOnlyList<AudioSpan> _audioSpans = [];

    public override bool HasMetadata => true;

    public override double Duration { get; } = duration;

    public override bool IsComplete => true;

    public override bool CorsSameOrigin { get; } = corsSameOrigin;

    public override IReadOnlyList<(double Start, double End)> BufferedRanges { get; } = [(0, duration)];

    public override IReadOnlyList<(double Start, double End)> SeekableRanges => BufferedRanges;

    public override IReadOnlyList<AudioSpan> AudioSpans => _audioSpans;

    /// <summary>The decoded audio track, or null when the resource has none.</summary>
    public DecodedAudio? Audio
    {
        get => AudioSpans.Count == 0 ? null : AudioSpans[0].Audio;
        init => _audioSpans = value is null ? [] : [new AudioSpan(0, value)];
    }
}

/// <summary>How a media fetch ended.</summary>
public abstract record MediaFetchResult
{
    private MediaFetchResult()
    {
    }

    /// <summary>The resource was fetched and decoded.</summary>
    public sealed record Loaded(LoadedMedia Media) : MediaFetchResult;

    /// <summary>The fetch failed.</summary>
    public sealed record NetworkError : MediaFetchResult;

    /// <summary>The bytes arrived in a format the engine cannot decode.</summary>
    public sealed record Unsupported : MediaFetchResult;

    /// <summary>The fetch streamed into the resource it attached with
    /// <see cref="HtmlMediaElements.AttachResource"/>, and all its data arrived.</summary>
    public sealed record Completed : MediaFetchResult;
}

/// <summary>A media resource that the host fetches, then completes with <see cref="HtmlMediaElements.Finish"/>.</summary>
/// <param name="Element">The media element.</param>
/// <param name="Generation">Identifies the load the fetch belongs to.</param>
public abstract record MediaFetch(Element Element, int Generation)
{
    public sealed record FromUrl(Element Element, StarlingUrl Url, ImageCorsMode Cors, int Generation) : MediaFetch(Element, Generation);

    public sealed record FromBlob(Element Element, ReadOnlyMemory<byte> Bytes, int Generation) : MediaFetch(Element, Generation);
}

/// <summary>
/// HTML §4.8.11 media elements: the load and resource selection algorithms, ready states, playback and the
/// events they fire. A page host attaches to a document. Events and promise settlements then run as tasks in
/// <see cref="Pump"/>, and playback advances only when the host calls <see cref="Advance"/> with its frame clock.
/// Elements of a document without a host keep their initial state.
/// </summary>
public static partial class HtmlMediaElements
{
    public const ushort NetworkEmpty = 0;
    public const ushort NetworkIdle = 1;
    public const ushort NetworkLoading = 2;
    public const ushort NetworkNoSource = 3;

    public const ushort HaveNothing = 0;
    public const ushort HaveMetadata = 1;
    public const ushort HaveCurrentData = 2;
    public const ushort HaveFutureData = 3;
    public const ushort HaveEnoughData = 4;

    // HTML §4.8.11.8: timeupdate fires every 15 to 250 ms while playing.
    private const double TimeUpdateIntervalMs = 250;

    private static readonly ConditionalWeakTable<Element, MediaState> States = [];
    private static readonly ConditionalWeakTable<Document, DocumentMedia> Hosts = [];

    private sealed class DocumentMedia(Action? signal)
    {
        public Action? Signal { get; } = signal;

        public Queue<MediaTask> Tasks { get; } = new();

        public Queue<Element> Selections { get; } = new();

        public List<Element> Removed { get; } = [];

        public HashSet<Element> Playing { get; } = new(ReferenceEqualityComparer.Instance);

        // Continuations of the document's load that wait for its media to stop delaying the load event.
        public List<Action> LoadWaiters { get; } = [];

        public Queue<TrackFetch> TrackFetches { get; } = new();

        public double NowMs { get; set; }

        // Read by audio threads, so they are replaced, never changed.
        public volatile AudioVoice[] Voices = [];

        public volatile StreamAudioVoice[] StreamVoices = [];
    }

    // One task of the media element event task source: an event, a step, or both.
    private record MediaTask(Element Target, string? EventType, Action? Step);

    private sealed record PlayTask(Element Target, string? EventType, Action<string?>[] Promises, string? Error)
        : MediaTask(Target, EventType, null);

    private sealed class MediaState(Element element)
    {
        public Action? UpdateCaptures { get; set; }

        public ushort NetworkState { get; set; }

        public ushort ReadyState { get; set; }

        public MediaError? Error { get; set; }

        public string CurrentSrc { get; set; } = "";

        public MediaResource? Media { get; set; }

        public bool Paused { get; set; } = true;

        public bool ShowPoster { get; set; } = true;

        public bool Seeking { get; set; }

        public double Position { get; set; }

        public double DefaultStartPosition { get; set; }

        // The duration that the last durationchange reported.
        public double KnownDuration { get; set; } = double.NaN;

        // A seek waits for data at the position before it fires timeupdate and seeked.
        public bool SeekPending { get; set; }

        public double DefaultPlaybackRate { get; set; } = 1;

        public double PlaybackRate { get; set; } = 1;

        public bool PreservesPitch { get; set; } = true;

        public double Volume { get; set; } = 1;

        public bool Muted { get; set; } = element.HasAttribute("muted");

        public bool CanAutoplay { get; set; } = true;

        public bool LoadedDataFired { get; set; }

        public bool DelaysLoad { get; set; }

        // Advances on each run of the load algorithm. Fetches and selections of older runs do nothing.
        public int Generation { get; set; }

        public bool SelectionScheduled { get; set; }

        // Resource selection from source children waits for another source element after the last failed.
        public bool WaitingForSource { get; set; }

        public Node? SourcePointer { get; set; }

        public Element? CurrentSource { get; set; }

        public List<Action<string?>> PendingPlay { get; } = [];

        public List<(double Start, double End)> Played { get; } = [];

        // The frame clock time and media position from which playback advances, or null while not potentially
        // playing. Positions derive from this anchor, not from a sum of frame steps, so they do not drift.
        public (double Ms, double Position)? Clock { get; set; }

        public double LastTimeUpdateMs { get; set; }

        // The position at the last run of "time marches on", or null before the first run.
        public double? LastCueTime { get; set; }

        public bool PendingTextTrackChange { get; set; }

        public bool DidAutomaticTrackSelection { get; set; }

        public List<TextTrackCue> NewlyIntroducedCues { get; } = [];
    }

    /// <summary>Installs the host for media elements of <paramref name="document"/>, or removes it when
    /// <paramref name="signal"/> is null and <paramref name="attach"/> is false. <paramref name="signal"/> tells the
    /// host that <see cref="Pump"/> has work.</summary>
    public static void Attach(Document document, bool attach, Action? signal)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (!attach)
        {
            // Without a host, no media of the document delays its load any longer.
            if (Hosts.TryGetValue(document, out var old))
            {
                Hosts.Remove(document);
                RunLoadWaiters(old);
            }

            return;
        }

        Hosts.AddOrUpdate(document, new DocumentMedia(signal));
        foreach (var element in document.ShadowIncludingDescendants().OfType<Element>())
        {
            // Track elements parsed before the host attached join their media element now, in tree order.
            if (IsTrackElement(element) && element.ParentNode is Element trackParent && IsMedia(trackParent))
            {
                TrackInserted(trackParent, element);
                continue;
            }

            if (IsMedia(element) && (element.HasAttribute("src") || FirstSource(element) is not null))
            {
                Load(element);
            }
        }
    }

    public static bool IsMedia(Element element)
    {
        ArgumentNullException.ThrowIfNull(element);
        return element.Namespace == Element.HtmlNamespace && element.LocalName is "audio" or "video";
    }

    /// <summary>True when the document has media work that <see cref="Pump"/> would do now.</summary>
    public static bool HasWork(Document document)
        => Hosts.TryGetValue(document, out var host) && (host.Tasks.Count > 0 || host.Selections.Count > 0 || host.Removed.Count > 0 || host.TrackFetches.Count > 0);

    /// <summary>True while a media element of the document delays its load event (HTML §4.8.11.5). A resource
    /// selection that waits to run counts: HTML sets the element's delaying-the-load-event flag before it awaits a
    /// stable state.</summary>
    public static bool DelaysLoadEvent(Document document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return Hosts.TryGetValue(document, out var host) && DelaysLoadEvent(document, host);
    }

    /// <summary>
    /// HTML "the end" step 7 for <paramref name="document"/>: returns false when no media element delays its load
    /// event, so the caller fires <c>load</c> now. Otherwise returns true and calls <paramref name="resume"/> once,
    /// on the thread that runs the document's media tasks, when no media element delays it any longer or the
    /// document loses its media host.
    /// </summary>
    public static bool DelayLoadEvent(Document document, Action resume)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(resume);
        if (!Hosts.TryGetValue(document, out var host) || !DelaysLoadEvent(document, host))
        {
            return false;
        }

        host.LoadWaiters.Add(resume);
        return true;
    }

    private static bool DelaysLoadEvent(Document document, DocumentMedia host)
    {
        if (host.Selections.Count > 0)
        {
            return true;
        }

        foreach (var (element, state) in States)
        {
            if (state.DelaysLoad && ReferenceEquals(element.OwnerDocument, document))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Runs the scheduled resource selections, the removal checks and the queued media tasks. Calls
    /// <paramref name="startFetch"/> for each resource to fetch and <paramref name="fire"/> for each event.
    /// Returns true when it did any work.
    /// </summary>
    public static bool Pump(Document document, Func<string, StarlingUrl?> resolveUrl, Action<MediaFetch> startFetch, Action<Element, string> fire)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(resolveUrl);
        ArgumentNullException.ThrowIfNull(startFetch);
        ArgumentNullException.ThrowIfNull(fire);
        if (!Hosts.TryGetValue(document, out var host))
        {
            return false;
        }

        var worked = false;
        // Listeners can queue more work. The bound stops a page that keeps queueing from holding the host.
        for (var round = 0; round < 64 && (host.Selections.Count > 0 || host.Removed.Count > 0 || host.Tasks.Count > 0); round++)
        {
            worked = true;
            while (host.Selections.TryDequeue(out var element))
            {
                if (States.TryGetValue(element, out var state) && state.SelectionScheduled)
                {
                    state.SelectionScheduled = false;
                    if (SelectResource(element, state, host, resolveUrl) is { } fetch)
                    {
                        startFetch(fetch);
                    }
                }
            }

            if (host.Removed.Count > 0)
            {
                var removed = host.Removed.ToArray();
                host.Removed.Clear();
                foreach (var element in removed)
                {
                    // HTML §4.8.11: a media element removed from its document pauses, unless it was inserted again.
                    if (!element.IsConnected && States.TryGetValue(element, out var state))
                    {
                        InternalPause(element, state, host);
                    }
                }
            }

            var count = host.Tasks.Count;
            for (var i = 0; i < count && host.Tasks.TryDequeue(out var task); i++)
            {
                task.Step?.Invoke();
                StateIfAny(task.Target)?.UpdateCaptures?.Invoke();
                if (task.EventType is { } type)
                {
                    fire(task.Target, type);
                }

                if (task is PlayTask play)
                {
                    Settle(play.Promises, play.Error);
                }
            }
        }

        if (worked)
        {
            PublishVoices(host);
        }

        if (host.LoadWaiters.Count > 0 && !DelaysLoadEvent(document, host))
        {
            RunLoadWaiters(host);
        }

        return worked;
    }

    private static void RunLoadWaiters(DocumentMedia host)
    {
        var waiters = host.LoadWaiters.ToArray();
        host.LoadWaiters.Clear();
        foreach (var resume in waiters)
        {
            resume();
        }
    }

    /// <summary>
    /// Moves playback of the document's playing media elements to the frame clock time <paramref name="nowMs"/>,
    /// in milliseconds. Fires <c>timeupdate</c> at most every 250 ms of it, and ends or loops playback at the end
    /// of the resource. The clock never moves backwards. Returns true when a position changed.
    /// </summary>
    public static bool Advance(Document document, double nowMs)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (!Hosts.TryGetValue(document, out var host) || nowMs <= host.NowMs)
        {
            return false;
        }

        host.NowMs = nowMs;
        Captures.TryGetValue(document, out var captures);
        if (host.Playing.Count == 0)
        {
            PumpCaptures(captures, nowMs);
            PublishVoices(host);
            return false;
        }

        var changed = false;
        foreach (var element in host.Playing.ToArray())
        {
            if (!States.TryGetValue(element, out var state) || !IsPotentiallyPlaying(state) || state.Media is not { } media)
            {
                host.Playing.Remove(element);
                continue;
            }

            if (state.Clock is not var (clockMs, clockPosition))
            {
                state.Clock = (nowMs, state.Position);
                continue;
            }

            // Whole microseconds, so frame times with a fractional origin give exact whole-millisecond steps.
            var elapsed = Math.Round(nowMs - clockMs, 3) / 1000;
            // Playback stops at the edge of the buffered range that holds the position.
            var (low, high) = RangeAt(media, state.Position) ?? (state.Position, state.Position);
            var next = Math.Clamp(clockPosition + (elapsed * state.PlaybackRate), Math.Max(0, low), high);
            if (next == state.Position)
            {
                UpdateReadiness(element, state, host);
                continue;
            }

            AddPlayed(state, state.Position, next);
            CapturePlayed(captures, element, state.Position, next);
            state.Position = next;
            changed = true;
            TimeMarchesOn(element, state, host, state.PlaybackRate > 0);
            if (media.IsComplete && next >= media.Duration && state.PlaybackRate > 0)
            {
                ReachEnd(element, state, host);
            }
            else
            {
                // A stall fires its own timeupdate and takes the element off the playing set.
                UpdateReadiness(element, state, host);
                if (host.Playing.Contains(element) && nowMs - state.LastTimeUpdateMs >= TimeUpdateIntervalMs)
                {
                    state.LastTimeUpdateMs = nowMs;
                    Queue(host, element, "timeupdate");
                }
            }
        }

        PumpCaptures(captures, nowMs);
        PublishVoices(host);
        return changed;
    }

    /// <summary>The audible voices of <paramref name="document"/> as of its last frame or media task run. Safe to
    /// call from any thread.</summary>
    public static IReadOnlyList<AudioVoice> AudioVoices(Document document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return Hosts.TryGetValue(document, out var host) ? host.Voices : [];
    }

    /// <summary>The voices of <paramref name="document"/> that play a <c>srcObject</c> stream's live audio, as of
    /// its last frame or media task run. Safe to call from any thread.</summary>
    public static IReadOnlyList<StreamAudioVoice> StreamAudioVoices(Document document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return Hosts.TryGetValue(document, out var host) ? host.StreamVoices : [];
    }

    // A stalled, paused, muted or reversed element is silent, so only forward playing elements with audio and
    // volume are voices.
    private static void PublishVoices(DocumentMedia host)
    {
        if (host.Playing.Count == 0)
        {
            if (host.Voices.Length > 0)
            {
                host.Voices = [];
            }

            if (host.StreamVoices.Length > 0)
            {
                host.StreamVoices = [];
            }

            return;
        }

        var voices = new List<AudioVoice>(host.Playing.Count);
        var streamVoices = new List<StreamAudioVoice>();
        foreach (var element in host.Playing)
        {
            if (!States.TryGetValue(element, out var state) || !IsPotentiallyPlaying(state) || state.PlaybackRate <= 0
                || state.Muted || state.Volume <= 0)
            {
                continue;
            }

            if (state.Media is MediaStreamResource { Provider: { AudioTrackCount: > 0 } provider })
            {
                var tracks = AudioTracks(element);
                List<StreamAudioInput>? inputs = null;
                for (var i = 0; i < provider.AudioTrackCount; i++)
                {
                    if (tracks.Item(i) is { Enabled: true } && provider.AudioTrackAt(i).Input is { } input)
                    {
                        (inputs ??= []).Add(input);
                    }
                }

                if (inputs is not null)
                {
                    streamVoices.Add(new StreamAudioVoice(element, inputs, state.Volume));
                }
            }
            else if (state.Media is { AudioSpans: { Count: > 0 } spans } && PlaysAudio(element))
            {
                voices.Add(new AudioVoice(element, spans, state.Position, state.PlaybackRate, state.Volume));
            }
        }

        host.Voices = [.. voices];
        host.StreamVoices = [.. streamVoices];
    }

    /// <summary>Completes the fetch for <paramref name="fetch"/>. A fetch of an earlier load does nothing.</summary>
    public static void Finish(MediaFetch fetch, MediaFetchResult result)
    {
        ArgumentNullException.ThrowIfNull(fetch);
        ArgumentNullException.ThrowIfNull(result);
        var element = fetch.Element;
        if (!States.TryGetValue(element, out var state) || state.Generation != fetch.Generation
            || state.NetworkState != NetworkLoading || element.OwnerDocument is not { } document
            || !Hosts.TryGetValue(document, out var host))
        {
            return;
        }

        if (state.Media is { } attached)
        {
            EndStream(element, state, host, attached, result);
            return;
        }

        if (result is not MediaFetchResult.Loaded { Media: var media })
        {
            if (state.CurrentSource is { } source)
            {
                // HTML resource selection, source children: fire error at the source and try the next one.
                Queue(host, source, "error");
                state.CurrentSource = null;
                ScheduleSelection(element, state, host);
            }
            else
            {
                SourceFailed(element, state, host);
            }

            return;
        }

        Attach(element, state, host, media);
        Queue(host, element, "progress");
        state.NetworkState = NetworkIdle;
        Queue(host, element, "suspend");
    }

    /// <summary>Makes <paramref name="resource"/> the resource of the load that <paramref name="fetch"/> belongs to,
    /// in place of a fetch, as a Media Source Extensions source does. A resource of an earlier load does nothing.
    /// The element reads its readiness from the resource at once and after each
    /// <see cref="ResourceChanged"/>.</summary>
    public static void AttachResource(MediaFetch fetch, MediaResource resource)
    {
        ArgumentNullException.ThrowIfNull(fetch);
        ArgumentNullException.ThrowIfNull(resource);
        var element = fetch.Element;
        if (States.TryGetValue(element, out var state) && state.Generation == fetch.Generation
            && state.NetworkState == NetworkLoading && HostOf(element) is { } host)
        {
            Attach(element, state, host, resource);
        }
    }

    /// <summary>The resource of <paramref name="element"/> gained or lost data, metadata or completeness: runs
    /// the HTML ready state steps again.</summary>
    public static void ResourceChanged(Element element)
    {
        ArgumentNullException.ThrowIfNull(element);
        if (States.TryGetValue(element, out var state) && state.Media is { } media && HostOf(element) is { } host)
        {
            UpdateReadiness(element, state, host);
            EndIfAtEnd(element, state, host, media);
        }
    }

    // The fetch of a resource it attached ended. HTML §4.8.11.5: after metadata, a fetch that fails is a fatal
    // network error and bad data is a decode error; both keep the data that arrived.
    private static void EndStream(Element element, MediaState state, DocumentMedia host, MediaResource media, MediaFetchResult result)
    {
        state.NetworkState = NetworkIdle;
        state.DelaysLoad = false;
        if (result is MediaFetchResult.Completed)
        {
            UpdateReadiness(element, state, host);
            EndIfAtEnd(element, state, host, media);
            Queue(host, element, "progress");
            Queue(host, element, "suspend");
            return;
        }

        state.Error = result is MediaFetchResult.NetworkError
            ? new MediaError(MediaError.MediaErrNetwork, "The fetch of the media resource failed.")
            : new MediaError(MediaError.MediaErrDecode, "The media resource could not be decoded.");
        state.Clock = null;
        host.Playing.Remove(element);
        Queue(host, element, "error");
    }

    // An element that waited for data at the end of a resource that is now complete reaches its end.
    private static void EndIfAtEnd(Element element, MediaState state, DocumentMedia host, MediaResource media)
    {
        if (!state.Paused && state.PlaybackRate > 0 && media.IsComplete && state.Position >= media.Duration
            && state.ReadyState >= HaveMetadata && !host.Playing.Contains(element))
        {
            ReachEnd(element, state, host);
        }
    }

    private static void Attach(Element element, MediaState state, DocumentMedia host, MediaResource resource)
    {
        SetMedia(element, state, resource);
        state.CurrentSource = null;
        UpdateReadiness(element, state, host);
    }

    // HTML §4.8.11.7 ready states: derives the ready state from the resource and the position, and fires the events
    // of each change.
    private static void UpdateReadiness(Element element, MediaState state, DocumentMedia host)
    {
        UpdateReadyState(element, state, host);
        FinishSeekIfReady(element, state, host);
    }

    private static void UpdateReadyState(Element element, MediaState state, DocumentMedia host)
    {
        if (state.Media is not { } media)
        {
            return;
        }

        if (state.ReadyState == HaveNothing)
        {
            if (!media.HasMetadata)
            {
                return;
            }

            AddResourceTracks(element, state, media);

            // "Once enough of the media data has been fetched to determine the duration".
            state.ReadyState = HaveMetadata;
            state.Position = 0;
            state.KnownDuration = media.Duration;
            Queue(host, element, "durationchange");
            if (element.LocalName == "video" && media.VideoWidth > 0)
            {
                Queue(host, element, "resize");
            }

            Queue(host, element, "loadedmetadata");
            if (state.DefaultStartPosition > 0)
            {
                Seek(element, state, host, state.DefaultStartPosition);
                state.DefaultStartPosition = 0;
            }
        }

        if (!media.Duration.Equals(state.KnownDuration))
        {
            state.KnownDuration = media.Duration;
            Queue(host, element, "durationchange");
        }

        var old = state.ReadyState;
        var next = ReadyStateAt(media, state.Position);
        if (next == old)
        {
            StartClock(element, state, host);
            return;
        }

        state.ReadyState = next;
        if (next >= HaveCurrentData)
        {
            state.DelaysLoad = false;
        }

        if (old >= HaveFutureData && next <= HaveCurrentData)
        {
            // Playback stalls for data: the position holds until more arrives.
            state.Clock = null;
            host.Playing.Remove(element);
            if (!state.Paused && !HasEndedPlayback(element, state))
            {
                Queue(host, element, "timeupdate");
                Queue(host, element, "waiting");
            }

            return;
        }

        if (old < HaveCurrentData && next >= HaveCurrentData && !state.LoadedDataFired)
        {
            state.LoadedDataFired = true;
            Queue(host, element, "loadeddata");
        }

        if (old <= HaveCurrentData && next >= HaveFutureData)
        {
            Queue(host, element, "canplay");
            if (!state.Paused)
            {
                NotifyPlaying(element, state, host);
            }
        }

        if (next == HaveEnoughData)
        {
            if (state.Paused && state.CanAutoplay && element.HasAttribute("autoplay"))
            {
                state.Paused = false;
                ShowPosterOff(element, state, host);
                Queue(host, element, "play");
                NotifyPlaying(element, state, host);
            }

            Queue(host, element, "canplaythrough");
        }

        StartClock(element, state, host);
    }

    // Seconds of data past the position that let playback continue without a stall, when the resource is not
    // complete to its end.
    private const double EnoughDataSeconds = 5;

    private static ushort ReadyStateAt(MediaResource media, double position)
    {
        if (RangeAt(media, position) is not var (_, end))
        {
            return HaveMetadata;
        }

        if ((media.IsComplete && end >= media.Duration) || end - position >= EnoughDataSeconds || (media.BufferFull && end > position))
        {
            return HaveEnoughData;
        }

        return end > position ? HaveFutureData : HaveCurrentData;
    }

    // The buffered range that holds the position, or null.
    private static (double Start, double End)? RangeAt(MediaResource media, double position)
    {
        foreach (var range in media.BufferedRanges)
        {
            if (position >= range.Start && position <= range.End)
            {
                return range;
            }
        }

        return null;
    }

    /// <summary>HTML §4.8.11.5: the fetch of <paramref name="fetch"/> was aborted, as by a stop of the document's
    /// load. Sets a <c>MEDIA_ERR_ABORTED</c> error and fires <c>abort</c>.</summary>
    public static void Abort(MediaFetch fetch)
    {
        ArgumentNullException.ThrowIfNull(fetch);
        var element = fetch.Element;
        if (!States.TryGetValue(element, out var state) || state.Generation != fetch.Generation
            || state.NetworkState != NetworkLoading || HostOf(element) is not { } host)
        {
            return;
        }

        state.Error = new MediaError(MediaError.MediaErrAborted, "The fetch of the media resource was aborted.");
        state.CurrentSource = null;
        state.DelaysLoad = false;
        Queue(host, element, "abort");
        if (state.ReadyState == HaveNothing)
        {
            state.NetworkState = NetworkEmpty;
            Queue(host, element, "emptied");
        }
        else
        {
            state.NetworkState = NetworkIdle;
        }
    }

    /// <summary>HTML: a <c>src</c> change loads again; a removed media element pauses.</summary>
    internal static void AttributeChanged(Element element, string name)
    {
        if (IsTrackElement(element))
        {
            TrackAttributeChanged(element, name);
            return;
        }

        if (name == "src" && IsMedia(element) && element.HasAttribute("src") && HostOf(element) is not null)
        {
            Load(element);
        }
    }

    internal static void ChildrenChanged(Node parent, Node child)
    {
        if (child is not Element element)
        {
            return;
        }

        if (IsTrackElement(element) && parent is Element trackParent && IsMedia(trackParent))
        {
            if (child.ParentNode == parent)
            {
                TrackInserted(trackParent, element);
            }
            else
            {
                TrackRemoved(trackParent, element);
            }

            return;
        }

        if (element is { LocalName: "source", Namespace: Element.HtmlNamespace } && parent is Element media && IsMedia(media)
            && child.ParentNode == parent && HostOf(media) is { } host)
        {
            // HTML §4.8.8: inserting a source into an empty media element selects a resource; a selection waiting for
            // another source resumes.
            var state = StateOf(media);
            if (state.NetworkState == NetworkEmpty)
            {
                StartSelection(media, state, host);
            }
            else if (state.WaitingForSource)
            {
                state.WaitingForSource = false;
                state.SourcePointer = element.PreviousSibling;
                state.NetworkState = NetworkLoading;
                state.DelaysLoad = true;
                ScheduleSelection(media, state, host);
            }

            return;
        }

        if (!child.IsConnected && child.OwnerDocument is { } document && Hosts.TryGetValue(document, out var removedHost))
        {
            foreach (var node in child.ShadowIncludingDescendants().Prepend(child))
            {
                if (node is Element candidate && IsMedia(candidate) && States.TryGetValue(candidate, out var state) && !state.Paused)
                {
                    removedHost.Removed.Add(candidate);
                    removedHost.Signal?.Invoke();
                }
            }
        }
    }

    /// <summary>HTML §4.8.11.5 the media element load algorithm.</summary>
    public static void Load(Element element)
    {
        ArgumentNullException.ThrowIfNull(element);
        if (HostOf(element) is not { } host)
        {
            return;
        }

        var state = StateOf(element);
        state.Generation++;
        state.SelectionScheduled = false;
        state.WaitingForSource = false;
        state.CurrentSource = null;
        // HTML §4.8.11.5: discard this element's tasks but settle their promises immediately in queue order.
        List<PlayTask>? settlements = null;
        var count = host.Tasks.Count;
        for (var i = 0; i < count; i++)
        {
            var task = host.Tasks.Dequeue();
            if (!ReferenceEquals(task.Target, element))
            {
                host.Tasks.Enqueue(task);
            }
            else if (task is PlayTask play)
            {
                (settlements ??= []).Add(play);
            }
        }

        if (settlements is not null)
        {
            foreach (var play in settlements)
            {
                Settle(play.Promises, play.Error);
            }
        }

        if (state.NetworkState is NetworkLoading or NetworkIdle)
        {
            Queue(host, element, "abort");
        }

        if (state.NetworkState != NetworkEmpty)
        {
            Queue(host, element, "emptied");
            SetMedia(element, state, null);
            ForgetTracks(element);
            state.ReadyState = HaveNothing;
            DeactivateCues(element, state);
            if (!state.Paused)
            {
                state.Paused = true;
                Settle(TakePendingPlay(state), "AbortError");
            }

            state.Seeking = false;
            state.SeekPending = false;
            state.Clock = null;
            host.Playing.Remove(element);
            if (state.Position != 0)
            {
                state.Position = 0;
                Queue(host, element, "timeupdate");
            }
        }

        state.PlaybackRate = state.DefaultPlaybackRate;
        state.Error = null;
        state.CanAutoplay = true;
        state.LoadedDataFired = false;
        state.Played.Clear();
        state.CurrentSrc = "";
        StartSelection(element, state, host);
    }

    // HTML resource selection algorithm, steps up to "await a stable state".
    private static void StartSelection(Element element, MediaState state, DocumentMedia host)
    {
        state.NetworkState = NetworkNoSource;
        state.ShowPoster = true;
        state.DelaysLoad = true;
        state.SourcePointer = null;
        ScheduleSelection(element, state, host);
    }

    private static void ScheduleSelection(Element element, MediaState state, DocumentMedia host)
    {
        state.SelectionScheduled = true;
        host.Selections.Enqueue(element);
        host.Signal?.Invoke();
    }

    // HTML resource selection after the stable state: object, attribute, then child candidates.
    private static MediaFetch? SelectResource(Element element, MediaState state, DocumentMedia host, Func<string, StarlingUrl?> resolveUrl)
    {
        if (AssignedProvider(element) is MediaBlob blob)
        {
            state.NetworkState = NetworkLoading;
            Queue(host, element, "loadstart");
            return new MediaFetch.FromBlob(element, blob.Bytes, state.Generation);
        }

        if (TrySelectStream(element, state, host) || TrySelectMediaSource(element, state, host))
        {
            return null;
        }

        if (element.GetAttribute("src") is { } src)
        {
            if (state.NetworkState == NetworkNoSource)
            {
                state.NetworkState = NetworkLoading;
                Queue(host, element, "loadstart");
            }

            // HTML: an empty src fails without a fetch.
            if (src.Length == 0 || resolveUrl(src) is not { } url)
            {
                SourceFailed(element, state, host);
                return null;
            }

            state.CurrentSrc = url.ToString();
            return new MediaFetch.FromUrl(element, url, HtmlImageElements.CorsMode(element), state.Generation);
        }

        var first = state.SourcePointer is null;
        for (var node = state.SourcePointer is null ? element.FirstChild : state.SourcePointer.NextSibling; node is not null; node = node.NextSibling)
        {
            state.SourcePointer = node;
            if (node is not Element { LocalName: "source", Namespace: Element.HtmlNamespace } source)
            {
                continue;
            }

            if (state.NetworkState == NetworkNoSource)
            {
                state.NetworkState = NetworkLoading;
                Queue(host, element, "loadstart");
            }

            var type = source.GetAttribute("type");
            if (source.GetAttribute("src") is not { Length: > 0 } sourceSrc || resolveUrl(sourceSrc) is not { } url
                || (!string.IsNullOrWhiteSpace(type) && MediaFormats.CanPlayType(type).Length == 0))
            {
                Queue(host, source, "error");
                continue;
            }

            state.CurrentSrc = url.ToString();
            state.CurrentSource = source;
            return new MediaFetch.FromUrl(element, url, HtmlImageElements.CorsMode(element), state.Generation);
        }

        if (first && state.NetworkState == NetworkNoSource)
        {
            // Step 6: neither a src attribute nor a source child.
            state.NetworkState = NetworkEmpty;
            state.DelaysLoad = false;
            return null;
        }

        // The candidates ran out: wait for another source element.
        state.NetworkState = NetworkNoSource;
        state.WaitingForSource = true;
        state.DelaysLoad = false;
        return null;
    }

    // HTML "dedicated media source failure steps".
    private static void SourceFailed(Element element, MediaState state, DocumentMedia host)
    {
        state.Error = new MediaError(MediaError.MediaErrSrcNotSupported, "The media resource could not be loaded or is in an unsupported format.");
        state.NetworkState = NetworkNoSource;
        state.ShowPoster = true;
        state.DelaysLoad = false;
        Queue(host, element, "error");
        RejectPendingPlay(state, host, element, "NotSupportedError");
    }

    // ---- Members of HTMLMediaElement ----

    public static MediaError? ErrorOf(Element element) => StateIfAny(element)?.Error;

    public static string CurrentSrc(Element element) => StateIfAny(element)?.CurrentSrc ?? "";

    public static ushort NetworkState(Element element) => StateIfAny(element)?.NetworkState ?? NetworkEmpty;

    public static ushort ReadyState(Element element) => StateIfAny(element)?.ReadyState ?? HaveNothing;

    public static bool IsSeeking(Element element) => StateIfAny(element)?.Seeking ?? false;

    public static bool IsPaused(Element element) => StateIfAny(element)?.Paused ?? true;

    /// <summary>HTML §4.8.11 the show poster flag: true from a load until playback or a seek starts.</summary>
    public static bool ShowPoster(Element element) => StateIfAny(element)?.ShowPoster ?? true;

    /// <summary>True while a media element of <paramref name="document"/> plays, so the host must keep running
    /// frames for its position to move.</summary>
    public static bool HasPlayingMedia(Document document)
        => Hosts.TryGetValue(document ?? throw new ArgumentNullException(nameof(document)), out var host) && host.Playing.Count > 0;

    /// <summary>The duration in seconds, or NaN before metadata.</summary>
    public static double Duration(Element element) => StateIfAny(element)?.Media?.Duration ?? double.NaN;

    public static double CurrentTime(Element element)
        => StateIfAny(element) is { } state ? (state.ReadyState == HaveNothing ? state.DefaultStartPosition : state.Position) : 0;

    /// <summary>The decoded resource, or null before metadata.</summary>
    public static MediaResource? MediaOf(Element element) => StateIfAny(element)?.Media;

    /// <summary>The output volume from 0 to 1, which is 0 while muted.</summary>
    public static double OutputVolume(Element element) => StateIfAny(element) is { } state ? (state.Muted ? 0 : state.Volume) : 1;

    /// <summary>HTML "ended playback" in the forwards direction, without the loop attribute.</summary>
    public static bool IsEnded(Element element)
        => StateIfAny(element) is { } state && HasEndedPlayback(element, state) && state.PlaybackRate >= 0;

    /// <summary>True when the element is playing now: not paused, not ended, with data and without error.</summary>
    public static bool IsPotentiallyPlaying(Element element) => StateIfAny(element) is { } state && IsPotentiallyPlaying(state);

    public static TimeRanges Buffered(Element element)
        => new(StateIfAny(element) is { Media: { } media } state && !HasStream(state) ? media.BufferedRanges : []);

    public static TimeRanges Seekable(Element element) => new(StateIfAny(element)?.Media?.SeekableRanges ?? []);

    public static TimeRanges Played(Element element) => new(StateIfAny(element)?.Played.ToArray() ?? []);

    /// <summary>Seeks to <paramref name="seconds"/>, or sets the default playback start position before metadata.</summary>
    public static void SetCurrentTime(Element element, double seconds)
    {
        var state = StateOf(element);
        if (HasStream(state))
        {
            return;
        }

        if (state.ReadyState == HaveNothing)
        {
            state.DefaultStartPosition = seconds;
            return;
        }

        if (HostOf(element) is { } host)
        {
            Seek(element, state, host, seconds);
        }
    }

    public static double DefaultPlaybackRate(Element element)
        => StateIfAny(element) is { } state && !HasStream(state) ? state.DefaultPlaybackRate : 1;

    public static void SetDefaultPlaybackRate(Element element, double rate)
    {
        var state = StateOf(element);
        if (HasStream(state) || state.DefaultPlaybackRate == rate)
        {
            return;
        }

        state.DefaultPlaybackRate = rate;
        QueueIfHosted(element, "ratechange");
    }

    public static double PlaybackRate(Element element) => StateIfAny(element)?.PlaybackRate ?? 1;

    /// <summary>Sets the playback rate. A negative rate plays backwards.</summary>
    /// <exception cref="DomException"><c>NotSupportedError</c> for a rate this engine cannot play.</exception>
    public static void SetPlaybackRate(Element element, double rate)
    {
        // Media Capture: a stream ignores the setter.
        var state = StateOf(element);
        if (HasStream(state))
        {
            return;
        }

        // HTML §4.8.11.8 lets the user agent reject unsupported rates; this engine plays rates up to 16 either way.
        if (Math.Abs(rate) > 16)
        {
            throw DomException.Create("NotSupportedError", "The playback rate is not supported.");
        }

        if (state.PlaybackRate == rate)
        {
            return;
        }

        state.PlaybackRate = rate;
        if (state.Clock is not null && HostOf(element) is { } host)
        {
            state.Clock = (host.NowMs, state.Position);
        }

        QueueIfHosted(element, "ratechange");
    }

    public static bool PreservesPitch(Element element) => StateIfAny(element)?.PreservesPitch ?? true;

    public static void SetPreservesPitch(Element element, bool value) => StateOf(element).PreservesPitch = value;

    public static double Volume(Element element) => StateIfAny(element)?.Volume ?? 1;

    /// <summary>Sets the volume, from 0 to 1.</summary>
    /// <exception cref="DomException"><c>IndexSizeError</c> for a volume outside 0 to 1.</exception>
    public static void SetVolume(Element element, double volume)
    {
        if (volume is < 0 or > 1)
        {
            throw DomException.Create("IndexSizeError", "The volume must be between 0 and 1.");
        }

        var state = StateOf(element);
        if (state.Volume == volume)
        {
            return;
        }

        state.Volume = volume;
        QueueIfHosted(element, "volumechange");
    }

    public static bool IsMuted(Element element) => StateIfAny(element)?.Muted ?? element.HasAttribute("muted");

    public static void SetMuted(Element element, bool muted)
    {
        var state = StateOf(element);
        if (state.Muted == muted)
        {
            return;
        }

        state.Muted = muted;
        QueueIfHosted(element, "volumechange");
    }

    public static uint VideoWidth(Element element) => (uint)(element.LocalName == "video" ? StateIfAny(element)?.Media?.VideoWidth ?? 0 : 0);

    public static uint VideoHeight(Element element) => (uint)(element.LocalName == "video" ? StateIfAny(element)?.Media?.VideoHeight ?? 0 : 0);

    /// <summary>HTML <c>play()</c>. <paramref name="settle"/> receives null to resolve the promise, or the name of
    /// the <c>DOMException</c> that rejects it. It runs as a task, except for an immediate rejection.</summary>
    public static void Play(Element element, Action<string?> settle)
    {
        ArgumentNullException.ThrowIfNull(element);
        ArgumentNullException.ThrowIfNull(settle);
        var state = StateOf(element);
        if (state.Error is { Code: MediaError.MediaErrSrcNotSupported })
        {
            settle("NotSupportedError");
            return;
        }

        if (HostOf(element) is not { } host)
        {
            // No host fetches or plays media for this document.
            settle("NotAllowedError");
            return;
        }

        state.PendingPlay.Add(settle);
        if (state.NetworkState == NetworkEmpty)
        {
            StartSelection(element, state, host);
        }

        if (state.Media is MediaStreamResource { Live: true } stream)
        {
            stream.Ended = false;
        }
        else if (HasEndedPlayback(element, state) && state.PlaybackRate >= 0 && !HasStream(state))
        {
            Seek(element, state, host, 0);
        }

        if (state.Paused)
        {
            state.Paused = false;
            ShowPosterOff(element, state, host);
            Queue(host, element, "play");
            if (state.ReadyState <= HaveCurrentData)
            {
                Queue(host, element, "waiting");
            }
            else
            {
                NotifyPlaying(element, state, host);
            }
        }
        else if (state.ReadyState >= HaveFutureData)
        {
            ResolvePendingPlay(state, host, element);
        }

        state.CanAutoplay = false;
        StartClock(element, state, host);
    }

    /// <summary>HTML <c>pause()</c>.</summary>
    public static void Pause(Element element)
    {
        ArgumentNullException.ThrowIfNull(element);
        if (HostOf(element) is not { } host)
        {
            StateOf(element).Paused = true;
            return;
        }

        var state = StateOf(element);
        if (state.NetworkState == NetworkEmpty)
        {
            StartSelection(element, state, host);
        }

        InternalPause(element, state, host);
    }

    private static void InternalPause(Element element, MediaState state, DocumentMedia host)
    {
        state.CanAutoplay = false;
        if (state.Paused)
        {
            return;
        }

        state.Paused = true;
        state.Clock = null;
        host.Playing.Remove(element);
        var promises = TakePendingPlay(state);
        host.Tasks.Enqueue(new MediaTask(element, "timeupdate", null));
        host.Tasks.Enqueue(new PlayTask(element, "pause", promises, "AbortError"));
        host.Signal?.Invoke();
    }

    // HTML §4.8.11.9: in a gap, break ties toward the current playback position.
    private static double SeekTarget(IReadOnlyList<(double Start, double End)> ranges, double seconds, double current)
    {
        var previous = ranges[0].Start;
        foreach (var (start, end) in ranges)
        {
            if (seconds < start)
            {
                var left = seconds - previous;
                var right = start - seconds;
                return left < right || (left == right && current <= seconds) ? previous : start;
            }

            if (seconds <= end)
            {
                return seconds;
            }

            previous = end;
        }

        return previous;
    }

    private static void Seek(Element element, MediaState state, DocumentMedia host, double seconds)
    {
        if (state.ReadyState == HaveNothing || state.Media is not { } media)
        {
            return;
        }

        state.ShowPoster = false;
        var seekable = media.SeekableRanges;
        if (seekable.Count == 0)
        {
            state.Seeking = false;
            state.SeekPending = false;
            return;
        }

        state.Seeking = true;
        var target = SeekTarget(seekable, seconds, state.Position);
        Queue(host, element, "seeking");
        state.Position = target;
        state.Clock = state.Clock is null ? null : (host.NowMs, target);
        // A later seek takes over one that still waits for data (step 3).
        state.SeekPending = true;
        if (RangeAt(media, target) is null)
        {
            media.RequestData(target);
        }

        TimeMarchesOn(element, state, host, monotonic: false);
        UpdateReadiness(element, state, host);
    }

    // HTML §4.8.11.9 seek steps 12 to 17: once the data at the new position is decoded, the seek ends.
    private static void FinishSeekIfReady(Element element, MediaState state, DocumentMedia host)
    {
        if (!state.SeekPending || state.ReadyState < HaveCurrentData)
        {
            return;
        }

        state.SeekPending = false;
        TimeMarchesOn(element, state, host, monotonic: false);
        var generation = state.Generation;
        host.Tasks.Enqueue(new MediaTask(element, "timeupdate", () =>
        {
            if (state.Generation == generation && !state.SeekPending)
            {
                state.Seeking = false;
            }
        }));
        Queue(host, element, "seeked");
        if (state.PlaybackRate >= 0 && state.Media is { IsComplete: true } media && state.Position >= media.Duration)
        {
            ReachEnd(element, state, host);
        }
    }

    // HTML "reaches the end of the media resource when the direction of playback is forwards".
    private static void ReachEnd(Element element, MediaState state, DocumentMedia host)
    {
        if (element.HasAttribute("loop"))
        {
            // A zero-length window has nowhere to restart.
            if (state.Media?.SeekableRanges is [var first, ..] && first.Start < state.Position)
            {
                Seek(element, state, host, first.Start);
                state.Clock = (host.NowMs, state.Position);
            }

            return;
        }

        state.Clock = null;
        host.Playing.Remove(element);
        Queue(host, element, "timeupdate");
        if (!state.Paused)
        {
            state.Paused = true;
            var promises = TakePendingPlay(state);
            host.Tasks.Enqueue(new PlayTask(element, "pause", promises, "AbortError"));
        }

        Queue(host, element, "ended");
    }

    // HTML "notify about playing".
    private static void NotifyPlaying(Element element, MediaState state, DocumentMedia host)
    {
        var promises = TakePendingPlay(state);
        host.Tasks.Enqueue(new PlayTask(element, "playing", promises, null));
        host.Signal?.Invoke();
    }

    private static void ResolvePendingPlay(MediaState state, DocumentMedia host, Element element)
    {
        var promises = TakePendingPlay(state);
        host.Tasks.Enqueue(new PlayTask(element, null, promises, null));
        host.Signal?.Invoke();
    }

    private static void RejectPendingPlay(MediaState state, DocumentMedia host, Element element, string error)
    {
        var promises = TakePendingPlay(state);
        if (promises.Length > 0)
        {
            host.Tasks.Enqueue(new PlayTask(element, null, promises, error));
            host.Signal?.Invoke();
        }
    }

    private static Action<string?>[] TakePendingPlay(MediaState state)
    {
        var promises = state.PendingPlay.ToArray();
        state.PendingPlay.Clear();
        return promises;
    }

    private static void Settle(Action<string?>[] promises, string? error)
    {
        foreach (var settle in promises)
        {
            settle(error);
        }
    }

    private static void StartClock(Element element, MediaState state, DocumentMedia host)
    {
        // Playback starts from the next frame, since the host may have moved the clock since the last one.
        if (IsPotentiallyPlaying(state) && host.Playing.Add(element))
        {
            state.Clock = null;
            state.LastTimeUpdateMs = host.NowMs;
        }
    }

    private static bool IsPotentiallyPlaying(MediaState state)
        => !state.Paused && state.ReadyState >= HaveFutureData && state.Error is null
            && state.Media is { } media && media is not MediaStreamResource { Ended: true }
            && !(state.PlaybackRate >= 0 ? media.IsComplete && state.Position >= media.Duration : state.Position <= 0);

    private static bool HasEndedPlayback(Element element, MediaState state)
        => state.ReadyState >= HaveMetadata && (state.Media is MediaStreamResource { Ended: true }
            || (state.Media is { IsComplete: true } media && state.Position >= media.Duration && !element.HasAttribute("loop")));

    private static void AddPlayed(MediaState state, double from, double to)
    {
        var (start, end) = from <= to ? (from, to) : (to, from);
        var ranges = state.Played;
        ranges.Add((start, end));
        ranges.Sort((a, b) => a.Start.CompareTo(b.Start));
        for (var i = 1; i < ranges.Count;)
        {
            if (ranges[i].Start <= ranges[i - 1].End)
            {
                ranges[i - 1] = (ranges[i - 1].Start, Math.Max(ranges[i - 1].End, ranges[i].End));
                ranges.RemoveAt(i);
            }
            else
            {
                i++;
            }
        }
    }

    // The decoded resource sizes a video's box, so a change lays the element out again.
    private static void SetMedia(Element element, MediaState state, MediaResource? media)
    {
        if (ReferenceEquals(state.Media, media))
        {
            return;
        }

        var old = state.Media;
        state.Media = media;
        old?.Detach();
        InvalidateMediaLayout(element);
    }

    private static void InvalidateMediaLayout(Element element)
    {
        if (element.OwnerDocument is { } document)
        {
            document.BumpMutationVersion();
            document.BumpLayoutInvalidationVersion();
            document.BumpRenderInvalidationVersion();
            document.RecordLayoutMutation(element, LayoutChangeKind.LayoutRelevantAttr);
        }
    }

    private static void Queue(DocumentMedia host, Element target, string type)
    {
        host.Tasks.Enqueue(new MediaTask(target, type, null));
        host.Signal?.Invoke();
    }

    private static void QueueIfHosted(Element element, string type)
    {
        if (HostOf(element) is { } host)
        {
            Queue(host, element, type);
        }
    }

    private static DocumentMedia? HostOf(Element element)
        => element.OwnerDocument is { } document && Hosts.TryGetValue(document, out var host) ? host : null;

    // Capture listeners can run page script. Notify them only at media task boundaries.
    internal static void ObservePlayback(Element element, Action update) => StateOf(element).UpdateCaptures += update;

    private static MediaState StateOf(Element element) => States.GetValue(element, static e => new MediaState(e));

    private static MediaState? StateIfAny(Element element) => States.TryGetValue(element, out var state) ? state : null;

    private static Element? FirstSource(Element media)
    {
        for (var node = media.FirstChild; node is not null; node = node.NextSibling)
        {
            if (node is Element { LocalName: "source", Namespace: Element.HtmlNamespace } source)
            {
                return source;
            }
        }

        return null;
    }
}

/// <summary>The <c>HTMLMediaElement</c> and <c>HTMLVideoElement</c> members that the generated bindings call.</summary>
public static class HtmlMediaElementMembers
{
    extension(Element element)
    {
        public MediaError? MediaElementError => HtmlMediaElements.ErrorOf(element);

        public AudioTrackList MediaAudioTracks => HtmlMediaElements.AudioTracks(element);

        public VideoTrackList MediaVideoTracks => HtmlMediaElements.VideoTracks(element);

        public TextTrackList MediaTextTracks => HtmlMediaElements.TextTracks(element);

        public ushort TrackReadyState => HtmlMediaElements.TrackReadyState(element);

        public TextTrack TrackTextTrack => HtmlMediaElements.TrackOf(element);

        public string MediaCurrentSrc => HtmlMediaElements.CurrentSrc(element);

        public ushort MediaNetworkState => HtmlMediaElements.NetworkState(element);

        public TimeRanges MediaBuffered => HtmlMediaElements.Buffered(element);

        public ushort MediaReadyState => HtmlMediaElements.ReadyState(element);

        public bool MediaSeeking => HtmlMediaElements.IsSeeking(element);

        public double MediaCurrentTime
        {
            get => HtmlMediaElements.CurrentTime(element);
            set => HtmlMediaElements.SetCurrentTime(element, value);
        }

        public double MediaDuration => HtmlMediaElements.Duration(element);

        public bool MediaPaused => HtmlMediaElements.IsPaused(element);

        public double MediaDefaultPlaybackRate
        {
            get => HtmlMediaElements.DefaultPlaybackRate(element);
            set => HtmlMediaElements.SetDefaultPlaybackRate(element, value);
        }

        public double MediaPlaybackRate
        {
            get => HtmlMediaElements.PlaybackRate(element);
            set => HtmlMediaElements.SetPlaybackRate(element, value);
        }

        public bool MediaPreservesPitch
        {
            get => HtmlMediaElements.PreservesPitch(element);
            set => HtmlMediaElements.SetPreservesPitch(element, value);
        }

        public TimeRanges MediaPlayed => HtmlMediaElements.Played(element);

        public TimeRanges MediaSeekable => HtmlMediaElements.Seekable(element);

        public bool MediaEnded => HtmlMediaElements.IsEnded(element);

        public double MediaVolume
        {
            get => HtmlMediaElements.Volume(element);
            set => HtmlMediaElements.SetVolume(element, value);
        }

        public bool MediaMuted
        {
            get => HtmlMediaElements.IsMuted(element);
            set => HtmlMediaElements.SetMuted(element, value);
        }

        public uint MediaVideoWidth => HtmlMediaElements.VideoWidth(element);

        public uint MediaVideoHeight => HtmlMediaElements.VideoHeight(element);

        public void MediaLoad() => HtmlMediaElements.Load(element);

        public void MediaPause() => HtmlMediaElements.Pause(element);

        /// <summary>HTML <c>fastSeek()</c>: an exact seek, which this engine can always afford.</summary>
        public void MediaFastSeek(double time) => HtmlMediaElements.SetCurrentTime(element, time);
    }
}
