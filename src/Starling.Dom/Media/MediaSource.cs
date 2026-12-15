// SPDX-License-Identifier: Apache-2.0
using System.Globalization;
using Starling.Common.Media;
using Starling.Dom.Events;

namespace Starling.Dom.Media;

/// <summary>Media Source Extensions <c>ReadyState</c>.</summary>
public enum ReadyState
{
    Unknown = 0,
    Closed,
    Open,
    Ended,
}

/// <summary>Media Source Extensions <c>EndOfStreamError</c>.</summary>
public enum EndOfStreamError
{
    Unknown = 0,
    Network,
    Decode,
}

/// <summary>
/// Media Source Extensions §3. A media element plays one buffer through <see cref="MediaSourceResource"/>.
/// </summary>
public sealed class MediaSource : EventTarget
{
    /// <summary>The MPEG audio byte stream format forbids a codecs parameter.</summary>
    public const string MpegAudioType = "audio/mpeg";

    internal Func<byte[], (DecodedAudio? Audio, DecodedVideo? Video)>? DecodeContainer { get; set; }

    private readonly Func<MpegAudioFrameDecoder> _createDecoder;
    private static long s_lastAudioTrackId;

    private readonly Action<Action> _queueTask;
    private double _duration = double.NaN;
    private (double Start, double End)? _liveSeekableRange;
    private MediaSourceHandle? _handle;
    private int _everAttached;

    // Set while attached. A source in a dedicated worker reaches its element on the window's thread through
    // _postToElement, and the element reads _view, which the worker replaces before each notification.
    private Action<Action>? _postToElement;
    private MediaSourceResource? _resource;
    private volatile MediaSourceView _view = MediaSourceView.Closed;

    // What a worker source knows of its element: the element's thread publishes it at attachment and after each
    // notification, so the worker never reads the element's state across threads.
    private volatile ElementSnapshot _element = ElementSnapshot.None;

    /// <summary>Creates a closed source in a window.</summary>
    /// <param name="document">The associated document of the creating window; its task queue runs the events.</param>
    /// <param name="createDecoder">Creates an MPEG audio frame decoder for each run of continuous frames.</param>
    public MediaSource(Document document, Func<MpegAudioFrameDecoder> createDecoder)
        : this(task => HtmlPopover.QueueTask(document ?? throw new ArgumentNullException(nameof(document)), task), createDecoder, inWorker: false)
    {
    }

    private MediaSource(Action<Action> queueTask, Func<MpegAudioFrameDecoder> createDecoder, bool inWorker)
    {
        ArgumentNullException.ThrowIfNull(createDecoder);
        _queueTask = queueTask;
        _createDecoder = createDecoder;
        InWorker = inWorker;
    }

    /// <summary>Creates a closed source in a dedicated worker. It attaches to a media element only through its
    /// <see cref="Handle"/>.</summary>
    /// <param name="queueTask">Queues a task on the worker's event loop. Must accept calls from any thread.</param>
    /// <param name="createDecoder">Creates an MPEG audio frame decoder for each run of continuous frames.</param>
    public static MediaSource InDedicatedWorker(Action<Action> queueTask, Func<MpegAudioFrameDecoder> createDecoder)
    {
        ArgumentNullException.ThrowIfNull(queueTask);
        return new MediaSource(queueTask, createDecoder, inWorker: true);
    }

    public SourceBufferList SourceBuffers { get; } = new();

    public SourceBufferList ActiveSourceBuffers { get; } = new();

    public ReadyState ReadyState { get; private set; } = ReadyState.Closed;

    /// <summary>§3.5: the presentation length in seconds; NaN while closed or before the first frame.</summary>
    public double Duration => ReadyState == ReadyState.Closed ? double.NaN : _duration;

    /// <summary>True for a source constructed in a dedicated worker.</summary>
    internal bool InWorker { get; }

    /// <summary>§3.1 <c>handle</c>: the same object on every read.</summary>
    internal MediaSourceHandle Handle => _handle ??= new MediaSourceHandle(this);

    /// <summary>The media element this source is attached to, or null while closed. In a worker, the source reads
    /// the element's error and position from the worker's thread; those reads are single atomic fields.</summary>
    internal Element? Element { get; private set; }

    /// <summary>§5.5.4 prepare append step 3: the attached element has an error. A worker source sees the element as
    /// of its last notification.</summary>
    internal bool ElementHasError => Element is { } element && (InWorker ? _element.HasError : HtmlMediaElements.ErrorOf(element) is not null);

    /// <summary>§5.5.10 the current playback position that coded frame eviction keeps, or null while detached. A
    /// worker source sees the position as of its last notification, as the cross-context model allows.</summary>
    internal double? ElementPosition => Element is { } element ? (InWorker ? _element.Position : HtmlMediaElements.CurrentTime(element)) : null;

    /// <summary>What the attached element reads: live state in a window, the last published view in a worker.</summary>
    internal MediaSourceView View => InWorker ? _view : CurrentView();

    /// <summary>§3.12 <c>isTypeSupported()</c>. Container streams require explicit codecs.</summary>
    public static bool IsTypeSupported(string type)
    {
        ArgumentNullException.ThrowIfNull(type);
        if (string.Equals(type, MpegAudioType, StringComparison.OrdinalIgnoreCase))
        {
            return MediaFormats.CanPlayType(MpegAudioType).Length > 0;
        }

        var separator = type.IndexOf(';');
        return separator > 0 && SourceBufferContainer.Supports(type.AsSpan(0, separator).Trim())
            && MediaFormats.CanPlayType(type) == "probably";
    }

    /// <summary>§3.5 setting <c>duration</c>.</summary>
    /// <exception cref="DomException"><c>InvalidStateError</c> while not open, while a buffer updates, or below
    /// the highest buffered frame start.</exception>
    /// <exception cref="WebIdlTypeError">The value is negative or NaN.</exception>
    public void SetDuration(double value)
    {
        if (value < 0 || double.IsNaN(value))
        {
            throw new WebIdlTypeError("The duration must not be negative or NaN.");
        }

        RequireOpen();
        if (AnyUpdating())
        {
            throw DomException.Create("InvalidStateError", "A SourceBuffer is updating.");
        }

        ChangeDuration(value, fromSetter: true);
    }

    /// <summary>§3.7 <c>addSourceBuffer()</c>.</summary>
    /// <exception cref="WebIdlTypeError">The type is empty.</exception>
    /// <exception cref="DomException"><c>NotSupportedError</c>, <c>QuotaExceededError</c> or <c>InvalidStateError</c>.</exception>
    public SourceBuffer AddSourceBuffer(string type)
    {
        ArgumentNullException.ThrowIfNull(type);
        if (type.Length == 0)
        {
            throw new WebIdlTypeError("The type is empty.");
        }

        if (!IsTypeSupported(type))
        {
            throw DomException.Create("NotSupportedError", $"The type '{type}' is not supported.");
        }

        // The media element plays one audio stream, so a second buffer is an unsupported configuration.
        if (SourceBuffers.Length > 0)
        {
            throw DomException.Create("QuotaExceededError", "This MediaSource supports one SourceBuffer.");
        }

        RequireOpen();
        var buffer = new SourceBuffer(this, _createDecoder, type);
        SourceBuffers.Add(buffer);
        Queue(SourceBuffers, "addsourcebuffer");
        return buffer;
    }

    /// <summary>§3.8 <c>removeSourceBuffer()</c>.</summary>
    /// <exception cref="DomException"><c>NotFoundError</c> for a buffer of another source or one already removed.</exception>
    public void RemoveSourceBuffer(SourceBuffer buffer)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        if (!SourceBuffers.Contains(buffer))
        {
            throw DomException.Create("NotFoundError", "The SourceBuffer is not in sourceBuffers.");
        }

        buffer.AbortForRemoval();
        RemoveAudioTrack(buffer);
        if (ActiveSourceBuffers.Remove(buffer))
        {
            Queue(ActiveSourceBuffers, "removesourcebuffer");
        }

        SourceBuffers.Remove(buffer);
        buffer.Release();
        Queue(SourceBuffers, "removesourcebuffer");
        ElementChanged();
    }

    /// <summary>§3.9 <c>endOfStream()</c>.</summary>
    /// <exception cref="DomException"><c>InvalidStateError</c> while not open or while a buffer updates.</exception>
    public void EndOfStream(EndOfStreamError? error)
    {
        RequireOpen();
        if (AnyUpdating())
        {
            throw DomException.Create("InvalidStateError", "A SourceBuffer is updating.");
        }

        RunEndOfStream(error);
    }

    /// <summary>§3.10 <c>setLiveSeekableRange()</c>.</summary>
    public void SetLiveSeekableRange(double start, double end)
    {
        RequireOpen();
        if (start < 0 || start > end)
        {
            throw new WebIdlTypeError("The start must be from 0 to the end.");
        }

        _liveSeekableRange = (start, end);
        ElementChanged();
    }

    /// <summary>§3.11 <c>clearLiveSeekableRange()</c>.</summary>
    public void ClearLiveSeekableRange()
    {
        RequireOpen();
        _liveSeekableRange = null;
        ElementChanged();
    }

    /// <summary>§3.15.1 sets [[has ever been attached]]. True when it was false.</summary>
    internal bool MarkEverAttached() => Interlocked.Exchange(ref _everAttached, 1) == 0;

    /// <summary>§3.15.1 attaching to a media element, on the element's thread. Returns the element's resource, or
    /// null when a window source is not closed, which makes the element run its media source failure steps. A
    /// worker source opens in a task on the worker.</summary>
    /// <param name="element">The media element.</param>
    /// <param name="postToElement">Queues a task on the element's event loop from any thread. Required for a worker
    /// source, which can attach only once.</param>
    internal MediaSourceResource? Attach(Element element, Action<Action>? postToElement)
    {
        if (!InWorker && ReadyState != ReadyState.Closed)
        {
            return null;
        }

        var resource = new MediaSourceResource(this);
        if (InWorker)
        {
            ArgumentNullException.ThrowIfNull(postToElement);
            ObserveElement(element);
            _queueTask(() => Open(element, postToElement, resource));
        }
        else
        {
            Open(element, null, resource);
        }

        return resource;
    }

    /// <summary>The element dropped this source's resource, on the element's thread.</summary>
    internal void DetachFromElement()
    {
        if (InWorker)
        {
            _queueTask(Detach);
        }
        else
        {
            Detach();
        }
    }

    private void Open(Element element, Action<Action>? postToElement, MediaSourceResource resource)
    {
        Element = element;
        _postToElement = postToElement;
        _resource = resource;
        ReadyState = ReadyState.Open;
        Queue(this, "sourceopen");
    }

    // §3.15.2 detaching from a media element.
    private void Detach()
    {
        if (ReadyState == ReadyState.Closed)
        {
            return;
        }

        ReadyState = ReadyState.Closed;
        Element = null;
        _postToElement = null;
        _resource = null;
        _view = MediaSourceView.Closed;
        _element = ElementSnapshot.None;
        _duration = double.NaN;
        _liveSeekableRange = null;
        ActiveSourceBuffers.Clear();
        Queue(ActiveSourceBuffers, "removesourcebuffer");
        foreach (var buffer in SourceBuffers.Buffers)
        {
            buffer.Release();
        }

        SourceBuffers.Clear();
        Queue(SourceBuffers, "removesourcebuffer");
        Queue(this, "sourceclose");
    }

    /// <summary>§10 the media element's <c>buffered</c>: the active buffers' ranges, with the last range reaching
    /// the highest end time once the stream has ended.</summary>
    internal IReadOnlyList<(double Start, double End)> ElementBuffered()
    {
        if (ActiveSourceBuffers.Length == 0)
        {
            return [];
        }

        var ranges = ActiveSourceBuffers.Item(0)!.Ranges();
        if (ReadyState != ReadyState.Ended || ranges.Count == 0)
        {
            return ranges;
        }

        var highest = HighestEndTime();
        var extended = ranges.ToList();
        extended[^1] = (extended[^1].Start, Math.Max(extended[^1].End, highest));
        return extended;
    }

    /// <summary>§10 the media element's <c>seekable</c>.</summary>
    internal IReadOnlyList<(double Start, double End)> ElementSeekable()
    {
        var duration = Duration;
        if (double.IsNaN(duration))
        {
            return [];
        }

        if (!double.IsPositiveInfinity(duration))
        {
            return [(0, duration)];
        }

        if (_liveSeekableRange is { } live)
        {
            var buffered = ElementBuffered();
            return buffered.Count == 0 ? [live] : [(Math.Min(live.Start, buffered[0].Start), Math.Max(live.End, buffered[^1].End))];
        }

        var all = ElementBuffered();
        return all.Count == 0 ? [] : [(0, all[^1].End)];
    }

    private MediaSourceView CurrentView() => new(ActiveSourceBuffers.Length > 0, Duration, ReadyState == ReadyState.Ended,
        ElementBuffered(), ElementSeekable(), ActiveSourceBuffers.Item(0)?.AudioSpans ?? [], ActiveSourceBuffers.Item(0)?.Video);

    internal void RequireOpen()
    {
        if (ReadyState != ReadyState.Open)
        {
            throw DomException.Create("InvalidStateError", "The MediaSource is not open.");
        }
    }

    /// <summary>Prepare append, remove and the setters of a buffer reopen an ended source.</summary>
    internal void ReopenIfEnded()
    {
        if (ReadyState == ReadyState.Ended)
        {
            ReadyState = ReadyState.Open;
            Queue(this, "sourceopen");
            ElementChanged();
        }
    }

    /// <summary>§5.5.7 step 1: an initialization segment without a duration signals an unbounded stream.</summary>
    internal void FirstFrameReceived(SourceBuffer buffer, double duration)
    {
        // The element reaches HAVE_METADATA once a buffer is active, so the buffer goes first.
        if (!ActiveSourceBuffers.Contains(buffer))
        {
            ActiveSourceBuffers.Add(buffer);
            Queue(ActiveSourceBuffers, "addsourcebuffer");
        }

        if (double.IsNaN(_duration))
        {
            ChangeDuration(duration, fromSetter: false);
        }
        else
        {
            ElementChanged();
        }
    }

    /// <summary>§5.5.8 last step: frames beyond the duration extend it.</summary>
    internal void FramesAppended(double groupEnd)
    {
        if (groupEnd > _duration)
        {
            ChangeDuration(groupEnd, fromSetter: false);
        }

        ElementChanged();
    }

    /// <summary>§5.5.7 steps 3.2 and 7 for the one audio track of an MPEG audio stream. A window buffer lists
    /// the element's track too. A worker's buffer lists none, and the element's track is created in its window.</summary>
    internal void AudioTrackReceived(SourceBuffer buffer)
    {
        var track = new AudioTrack(Interlocked.Increment(ref s_lastAudioTrackId).ToString(CultureInfo.InvariantCulture), "main", "")
        {
            Enabled = true,
        };
        buffer.ElementTrack = track;
        if (!InWorker)
        {
            track.SourceBuffer = buffer;
            buffer.AudioTracks.Add(track);
            QueueTrackEvent(buffer.AudioTracks, "addtrack", track);
        }

        NotifyElement(element => HtmlMediaElements.AddAudioTrack(element, track));
    }

    /// <summary>§3.8 removeSourceBuffer() steps for the buffer's audio track.</summary>
    private void RemoveAudioTrack(SourceBuffer buffer)
    {
        if (buffer.ElementTrack is not { } track)
        {
            return;
        }

        buffer.ElementTrack = null;
        if (!InWorker)
        {
            track.SourceBuffer = null;
            if (buffer.AudioTracks.Remove(track))
            {
                QueueTrackEvent(buffer.AudioTracks, "removetrack", track);
                if (track.Enabled)
                {
                    Queue(buffer.AudioTracks, "change");
                }
            }
        }

        NotifyElement(element => HtmlMediaElements.RemoveAudioTrack(element, track));
    }

    /// <summary>A track of <paramref name="buffer"/>'s list was enabled or disabled: fire <c>change</c> at the
    /// list, and §3.15.5 changes to enabled track state update <see cref="ActiveSourceBuffers"/>.</summary>
    internal void AudioTrackToggled(SourceBuffer buffer)
    {
        Queue(buffer.AudioTracks, "change");
        var enabled = buffer.AudioTracks.AnyEnabled || buffer.Video is not null;
        if (!enabled && ActiveSourceBuffers.Remove(buffer))
        {
            Queue(ActiveSourceBuffers, "removesourcebuffer");
            ElementChanged();
        }
        else if (enabled && SourceBuffers.Contains(buffer) && !ActiveSourceBuffers.Contains(buffer))
        {
            ActiveSourceBuffers.Add(buffer);
            Queue(ActiveSourceBuffers, "addsourcebuffer");
            ElementChanged();
        }
    }

    private void QueueTrackEvent(AudioTrackList list, string type, AudioTrack track) =>
        _queueTask(() => list.DispatchEvent(new TrackEvent(type, default, track) { IsTrusted = true }));

    /// <summary>§3.15.7 end of stream.</summary>
    internal void RunEndOfStream(EndOfStreamError? error)
    {
        ReadyState = ReadyState.Ended;
        Queue(this, "sourceended");
        if (error is null)
        {
            ChangeDuration(HighestEndTime(), fromSetter: false);
            NotifyElement(HtmlMediaElements.MediaSourceEnded);
            return;
        }

        var network = error == EndOfStreamError.Network;
        NotifyElement(element => HtmlMediaElements.MediaSourceFailed(element, network));
    }

    /// <summary>Queues a task on the event loop of the realm that constructed this source.</summary>
    internal void QueueTask(Action task) => _queueTask(task);

    internal void Queue(EventTarget target, string type) =>
        _queueTask(() => target.DispatchEvent(new Event(type) { IsTrusted = true }));

    internal void ElementChanged() => NotifyElement(HtmlMediaElements.ResourceChanged);

    // Runs a media element step for the attached element. From a worker, the step runs later on the element's
    // thread, and only while the element still holds this attachment's resource.
    private void NotifyElement(Action<Element> step)
    {
        if (Element is not { } element)
        {
            return;
        }

        if (_postToElement is not { } post)
        {
            // A worker source whose worker ended has no element left to notify.
            if (!InWorker)
            {
                step(element);
            }

            return;
        }

        _view = CurrentView();
        var resource = _resource;
        post(() =>
        {
            if (ReferenceEquals(HtmlMediaElements.MediaOf(element), resource))
            {
                step(element);
                ObserveElement(element);
            }
        });
    }

    /// <summary>The worker that constructed this source was terminated or is closing, on the worker's thread.
    /// Media Source Extensions §10.1 and §10.2: the element's <c>buffered</c> and <c>seekable</c> become empty. Its
    /// ready state, network state and error stay as they were, and the worker runs no more tasks.</summary>
    internal void WorkerEnded()
    {
        if (InWorker)
        {
            _postToElement = null;
            _view = _view with { Buffered = [], Seekable = [], AudioSpans = [], Video = null };
        }
    }

    // On the element's thread.
    private void ObserveElement(Element element) =>
        _element = new ElementSnapshot(HtmlMediaElements.ErrorOf(element) is not null, HtmlMediaElements.CurrentTime(element));

    private sealed record ElementSnapshot(bool HasError, double Position)
    {
        public static ElementSnapshot None { get; } = new(false, 0);
    }

    // §3.15.6 duration change.
    private void ChangeDuration(double value, bool fromSetter)
    {
        if (_duration.Equals(value))
        {
            return;
        }

        if (fromSetter)
        {
            foreach (var buffer in SourceBuffers.Buffers)
            {
                if (value < buffer.HighestFrameStart())
                {
                    throw DomException.Create("InvalidStateError", "The duration is below a buffered frame.");
                }
            }
        }

        _duration = Math.Max(value, HighestEndTime());
        NotifyElement(HtmlMediaElements.MediaSourceDurationChanged);
    }

    private double HighestEndTime()
    {
        double highest = 0;
        foreach (var buffer in SourceBuffers.Buffers)
        {
            highest = Math.Max(highest, buffer.HighestEndTime());
        }

        return highest;
    }

    private bool AnyUpdating()
    {
        foreach (var buffer in SourceBuffers.Buffers)
        {
            if (buffer.Updating)
            {
                return true;
            }
        }

        return false;
    }
}

/// <summary>What a media element reads from its attached <see cref="MediaSource"/> (Media Source Extensions §10).
/// Immutable, so it may cross from a worker's thread to the element's.</summary>
internal sealed record MediaSourceView(bool HasMetadata, double Duration, bool IsComplete,
    IReadOnlyList<(double Start, double End)> Buffered, IReadOnlyList<(double Start, double End)> Seekable,
    IReadOnlyList<AudioSpan> AudioSpans, SourceBufferVideo? Video)
{
    public static MediaSourceView Closed { get; } = new(false, double.NaN, false, [], [], [], null);
}
