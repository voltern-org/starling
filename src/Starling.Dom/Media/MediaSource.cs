// SPDX-License-Identifier: Apache-2.0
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
/// Media Source Extensions §3 <c>MediaSource</c> for the MPEG audio byte stream format (<c>audio/mpeg</c>). Script
/// appends MPEG audio frames through one <see cref="SourceBuffer"/>; each frame is decoded as it is appended, and a
/// media element plays the buffered audio through <see cref="MediaSourceResource"/>.
/// </summary>
public sealed class MediaSource : EventTarget
{
    /// <summary>The only type this source buffers: MPEG audio without a codecs parameter, which the MPEG audio
    /// byte stream format forbids.</summary>
    public const string MpegAudioType = "audio/mpeg";

    private readonly Func<MpegAudioFrameDecoder> _createDecoder;
    private double _duration = double.NaN;
    private (double Start, double End)? _liveSeekableRange;

    /// <summary>Creates a closed source.</summary>
    /// <param name="document">The associated document of the creating window; its task queue runs the events.</param>
    /// <param name="createDecoder">Creates an MPEG audio frame decoder for each run of continuous frames.</param>
    public MediaSource(Document document, Func<MpegAudioFrameDecoder> createDecoder)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(createDecoder);
        Document = document;
        _createDecoder = createDecoder;
    }

    public SourceBufferList SourceBuffers { get; } = new();

    public SourceBufferList ActiveSourceBuffers { get; } = new();

    public ReadyState ReadyState { get; private set; } = ReadyState.Closed;

    /// <summary>§3.5: the presentation length in seconds; NaN while closed or before the first frame.</summary>
    public double Duration => ReadyState == ReadyState.Closed ? double.NaN : _duration;

    internal Document Document { get; }

    /// <summary>The media element this source is attached to, or null while closed.</summary>
    internal Element? Element { get; private set; }

    /// <summary>§3.12 <c>isTypeSupported()</c>. Only <c>audio/mpeg</c>, and only when the media element plays it.</summary>
    public static bool IsTypeSupported(string type)
    {
        ArgumentNullException.ThrowIfNull(type);
        return string.Equals(type, MpegAudioType, StringComparison.OrdinalIgnoreCase)
            && MediaFormats.CanPlayType(MpegAudioType).Length > 0;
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
        var buffer = new SourceBuffer(this, _createDecoder);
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
    }

    /// <summary>§3.11 <c>clearLiveSeekableRange()</c>.</summary>
    public void ClearLiveSeekableRange()
    {
        RequireOpen();
        _liveSeekableRange = null;
    }

    /// <summary>§3.15.1 attaching to a media element. False when the source is already attached, which makes the
    /// element run its media source failure steps.</summary>
    internal bool Attach(Element element)
    {
        if (ReadyState != ReadyState.Closed)
        {
            return false;
        }

        Element = element;
        ReadyState = ReadyState.Open;
        Queue(this, "sourceopen");
        return true;
    }

    /// <summary>§3.15.2 detaching from a media element.</summary>
    internal void Detach()
    {
        if (ReadyState == ReadyState.Closed)
        {
            return;
        }

        ReadyState = ReadyState.Closed;
        Element = null;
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

    /// <summary>The decoded audio of the active buffer.</summary>
    internal IReadOnlyList<AudioSpan> AudioSpans() => ActiveSourceBuffers.Item(0)?.AudioSpans ?? [];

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

    /// <summary>§5.5.7 step 1: the first frame sets an unknown duration to positive infinity, since MPEG audio
    /// frames carry no presentation length. Also makes <paramref name="buffer"/> active, as its audio track is
    /// enabled.</summary>
    internal void FirstFrameReceived(SourceBuffer buffer)
    {
        // The element reaches HAVE_METADATA once a buffer is active, so the buffer goes first.
        if (!ActiveSourceBuffers.Contains(buffer))
        {
            ActiveSourceBuffers.Add(buffer);
            Queue(ActiveSourceBuffers, "addsourcebuffer");
        }

        if (double.IsNaN(_duration))
        {
            ChangeDuration(double.PositiveInfinity, fromSetter: false);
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

    /// <summary>§3.15.7 end of stream.</summary>
    internal void RunEndOfStream(EndOfStreamError? error)
    {
        ReadyState = ReadyState.Ended;
        Queue(this, "sourceended");
        if (error is null)
        {
            ChangeDuration(HighestEndTime(), fromSetter: false);
            if (Element is { } ended)
            {
                HtmlMediaElements.MediaSourceEnded(ended);
            }

            return;
        }

        if (Element is { } element)
        {
            HtmlMediaElements.MediaSourceFailed(element, error == EndOfStreamError.Network);
        }
    }

    internal void Queue(EventTarget target, string type) =>
        HtmlPopover.QueueTask(Document, () => target.DispatchEvent(new Event(type) { IsTrusted = true }));

    internal void ElementChanged()
    {
        if (Element is { } element)
        {
            HtmlMediaElements.ResourceChanged(element);
        }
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
        if (Element is { } element)
        {
            HtmlMediaElements.MediaSourceDurationChanged(element);
        }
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
