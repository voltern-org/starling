// SPDX-License-Identifier: Apache-2.0
using Starling.Common.Media;
using Starling.Dom.Events;

namespace Starling.Dom.Media;

/// <summary>Media Source Extensions <c>AppendMode</c>.</summary>
public enum AppendMode
{
    Unknown = 0,
    Segments,
    Sequence,
}

/// <summary>
/// Media Source Extensions §5 <c>SourceBuffer</c> for MPEG audio, WebM and fragmented MP4.
/// </summary>
public sealed partial class SourceBuffer : EventTarget
{
    // Decoded samples a buffer keeps, about six minutes of 48 kHz stereo.
    private const long MaxBufferedSamples = 32L * 1024 * 1024;

    // Icecast headers have no length; a longer one is not a header.
    private const int MaxIcecastHeader = 16 * 1024;

    // Frame times are sums of doubles, so adjacent frames can differ by rounding.
    private const double Adjacency = 1e-6;

    private readonly List<AudioSpan> _frames = [];
    private IReadOnlyList<AudioSpan>? _audioSnapshot;
    private readonly Func<MpegAudioFrameDecoder> _createDecoder;
    private MediaSource? _source;
    private byte[] _input = [];
    private AppendState _appendState;
    private MpegAudioFrameHeader? _firstHeader;
    private bool _pendingChangeType;
    private double? _groupStart;
    private double _groupEnd;
    private double? _lastDecodeTimestamp;
    private double? _lastFrameDuration;
    private double? _highestEnd;
    private bool _needRandomAccessPoint = true;
    private MpegAudioFrameDecoder? _decoder;
    private long _bufferedSamples;
    private int _operation;
    private Running _running;
    private double _appendWindowStart;
    private double _appendWindowEnd = double.PositiveInfinity;
    private double _timestampOffset;

    private enum Running
    {
        None = 0,
        Append,
        Remove,
    }

    private enum AppendState
    {
        WaitingForSegment = 0,
        ParsingInitSegment,
        ParsingMediaSegment,
    }

    internal SourceBuffer(MediaSource source, Func<MpegAudioFrameDecoder> createDecoder, string type)
    {
        _source = source;
        _createDecoder = createDecoder;
        _container = SourceBufferContainer.Create(type);
        Mode = _container is null ? AppendMode.Sequence : AppendMode.Segments;
        AudioTracks = new AudioTrackList(_ => _source?.AudioTrackToggled(this));
    }

    /// <summary>§5 <c>audioTracks</c>: the track this buffer created, in a window. A worker's buffer lists none.</summary>
    public AudioTrackList AudioTracks { get; }

    /// <summary>The track this buffer added to its media element's list, or null.</summary>
    internal AudioTrack? ElementTrack { get; set; }

    public AppendMode Mode { get; private set; }

    public bool Updating => _running != Running.None;

    public double TimestampOffset => _timestampOffset;

    public double AppendWindowStart => _appendWindowStart;

    public double AppendWindowEnd => _appendWindowEnd;

    /// <summary>§5.1 <c>buffered</c>.</summary>
    /// <exception cref="DomException"><c>InvalidStateError</c> after removal from its source.</exception>
    public TimeRanges Buffered
    {
        get
        {
            RequireAttached();
            return new TimeRanges(Ranges());
        }
    }

    /// <summary>§5.1 setting <c>mode</c>. The MPEG audio format generates timestamps, so "segments" is a TypeError.</summary>
    public void SetMode(AppendMode mode)
    {
        var source = RequireAttached();
        RequireIdle();
        if (mode == AppendMode.Segments && _container is null)
        {
            throw new WebIdlTypeError("The MPEG audio byte stream generates timestamps, so the mode must be \"sequence\".");
        }

        source.ReopenIfEnded();
        RequireNotParsingMediaSegment();
        _groupStart = mode == AppendMode.Sequence ? _groupEnd : null;
        Mode = mode;
    }

    /// <summary>§5.1 setting <c>timestampOffset</c>.</summary>
    public void SetTimestampOffset(double value)
    {
        var source = RequireAttached();
        RequireIdle();
        source.ReopenIfEnded();
        RequireNotParsingMediaSegment();
        _groupStart = Mode == AppendMode.Sequence ? value : null;
        _timestampOffset = value;
    }

    /// <summary>§5.1 setting <c>appendWindowStart</c>.</summary>
    public void SetAppendWindowStart(double value)
    {
        RequireAttached();
        RequireIdle();
        if (value < 0 || value >= _appendWindowEnd)
        {
            throw new WebIdlTypeError("appendWindowStart must be from 0 to below appendWindowEnd.");
        }

        _appendWindowStart = value;
    }

    /// <summary>§5.1 setting <c>appendWindowEnd</c>.</summary>
    public void SetAppendWindowEnd(double value)
    {
        RequireAttached();
        RequireIdle();
        if (double.IsNaN(value) || value <= _appendWindowStart)
        {
            throw new WebIdlTypeError("appendWindowEnd must be above appendWindowStart.");
        }

        _appendWindowEnd = value;
    }

    /// <summary>§5.2 <c>appendBuffer()</c>. Takes a copy of <paramref name="data"/>.</summary>
    public void AppendBuffer(ReadOnlySpan<byte> data)
    {
        var source = PrepareAppend();
        if (_container is not null && data.Length > SourceBufferContainer.MaxSegmentBytes - _input.Length)
        {
            throw DomException.Create("QuotaExceededError", "The pending segment exceeds the input limit.");
        }

        _input = [.. _input, .. data];
        _running = Running.Append;
        int operation = ++_operation;
        source.Queue(this, "updatestart");
        source.QueueTask(() =>
        {
            if (operation == _operation && Updating)
            {
                BufferAppend(source);
            }
        });
    }

    /// <summary>§5.2 <c>abort()</c>.</summary>
    public void Abort()
    {
        var source = RequireAttached();
        if (source.ReadyState != ReadyState.Open)
        {
            throw DomException.Create("InvalidStateError", "The MediaSource is not open.");
        }

        if (_running == Running.Remove)
        {
            throw DomException.Create("InvalidStateError", "A removal is running.");
        }

        if (Updating)
        {
            _operation++;
            _running = Running.None;
            source.Queue(this, "abort");
            source.Queue(this, "updateend");
        }

        ResetParserState();
        _appendWindowStart = 0;
        _appendWindowEnd = double.PositiveInfinity;
    }

    /// <summary>§5.2 <c>changeType()</c>.</summary>
    public void ChangeType(string type)
    {
        ArgumentNullException.ThrowIfNull(type);
        if (type.Length == 0)
        {
            throw new WebIdlTypeError("The type is empty.");
        }

        var source = RequireAttached();
        RequireIdle();
        if (!MediaSource.IsTypeSupported(type))
        {
            throw DomException.Create("NotSupportedError", $"The type '{type}' is not supported.");
        }

        source.ReopenIfEnded();
        ResetParserState();
        _container = SourceBufferContainer.Create(type);
        if (_container is null)
        {
            Mode = AppendMode.Sequence;
            _groupStart = _groupEnd;
        }

        _pendingChangeType = true;
    }

    /// <summary>§5.2 <c>remove()</c>.</summary>
    public void Remove(double start, double end)
    {
        var source = RequireAttached();
        RequireIdle();
        var duration = source.Duration;
        if (double.IsNaN(duration))
        {
            throw new WebIdlTypeError("The duration is not known.");
        }

        if (start < 0 || start > duration)
        {
            throw new WebIdlTypeError("start must be from 0 to the duration.");
        }

        if (double.IsNaN(end) || end <= start)
        {
            throw new WebIdlTypeError("end must be above start.");
        }

        source.ReopenIfEnded();
        _running = Running.Remove;
        int operation = ++_operation;
        source.Queue(this, "updatestart");
        source.QueueTask(() =>
        {
            if (operation != _operation)
            {
                return;
            }

            RemoveFrames(start, end);
            _running = Running.None;
            source.Queue(this, "update");
            source.Queue(this, "updateend");
            source.ElementChanged();
        });
    }

    internal IReadOnlyList<(double Start, double End)> Ranges()
    {
        var ranges = new List<(double Start, double End)>();
        foreach (var frame in _frames)
        {
            AddRange(ranges, frame.Start, frame.End);
        }

        return Video is null ? ranges : VideoRanges(ranges);
    }

    internal double HighestEndTime() => Math.Max(_frames.Count == 0 ? 0 : _frames.Max(static f => f.End),
        _videoFrames.Count == 0 ? 0 : _videoFrames[^1].End);

    internal double HighestFrameStart() => Math.Max(_frames.Count == 0 ? 0 : _frames[^1].Start,
        _videoFrames.Count == 0 ? 0 : _videoFrames[^1].Start);

    // The audio callback can still read an earlier snapshot while script edits the buffer.
    internal IReadOnlyList<AudioSpan> AudioSpans => _audioSnapshot ??= [.. _frames];

    /// <summary>§3.8 removeSourceBuffer() step 2: stop a running append.</summary>
    internal void AbortForRemoval()
    {
        if (Updating && _source is { } source)
        {
            _operation++;
            _running = Running.None;
            source.Queue(this, "abort");
            source.Queue(this, "updateend");
        }
    }

    /// <summary>The buffer left its source; its attributes now throw InvalidStateError.</summary>
    internal void Release()
    {
        _source = null;
        _container = null;
        _videoFrames.Clear();
        Video = null;
        _frames.Clear();
        _audioSnapshot = null;
        _input = [];
        _bufferedSamples = 0;
    }

    private MediaSource RequireAttached() =>
        _source ?? throw DomException.Create("InvalidStateError", "The SourceBuffer was removed from its MediaSource.");

    private void RequireIdle()
    {
        if (Updating)
        {
            throw DomException.Create("InvalidStateError", "The SourceBuffer is updating.");
        }
    }

    private void RequireNotParsingMediaSegment()
    {
        if (_appendState == AppendState.ParsingMediaSegment)
        {
            throw DomException.Create("InvalidStateError", "The SourceBuffer is in the middle of a frame.");
        }
    }

    // §5.5.4 prepare append.
    private MediaSource PrepareAppend()
    {
        var source = RequireAttached();
        RequireIdle();
        if (source.ElementHasError)
        {
            throw DomException.Create("InvalidStateError", "The media element has an error.");
        }

        source.ReopenIfEnded();
        EvictFrames(source);
        if (BufferFull)
        {
            throw DomException.Create("QuotaExceededError", "The SourceBuffer is full.");
        }

        return source;
    }

    // §5.5.5 buffer append.
    private void BufferAppend(MediaSource source)
    {
        if (_container is { } container ? !AppendContainer(source, container) : !RunSegmentParserLoop(source))
        {
            return;
        }

        _running = Running.None;
        source.Queue(this, "update");
        source.Queue(this, "updateend");
    }

    // §5.5.1 segment parser loop over the MPEG audio byte stream format. False after an append error.
    private bool RunSegmentParserLoop(MediaSource source)
    {
        int offset = 0;
        bool appended = false;
        var groupEndBefore = _groupEnd;
        while (offset < _input.Length)
        {
            var rest = _input.AsSpan(offset);
            if (_appendState == AppendState.WaitingForSegment)
            {
                int metadata = MetadataLength(rest, out bool complete);
                if (metadata < 0)
                {
                    break;
                }

                if (metadata > 0)
                {
                    if (!complete)
                    {
                        break;
                    }

                    offset += metadata;
                    continue;
                }

                if (!MpegAudioFrameHeader.MayStartFrame(rest))
                {
                    AppendError(source);
                    return false;
                }

                if (rest.Length < MpegAudioFrameHeader.Size)
                {
                    break;
                }

                if (!MpegAudioFrameHeader.TryParse(rest, out var header))
                {
                    AppendError(source);
                    return false;
                }

                _appendState = AppendState.ParsingInitSegment;
                if (!InitializationSegmentReceived(source, header))
                {
                    AppendError(source);
                    return false;
                }

                _appendState = AppendState.ParsingMediaSegment;
            }

            if (!MpegAudioFrameHeader.TryParse(rest, out var frameHeader) || rest.Length < frameHeader.FrameLength)
            {
                break;
            }

            if (!ProcessCodedFrame(source, frameHeader, rest[..frameHeader.FrameLength]))
            {
                AppendError(source);
                return false;
            }

            appended = true;
            offset += frameHeader.FrameLength;
            _appendState = AppendState.WaitingForSegment;
        }

        _input = _input[offset..];
        if (appended)
        {
            source.FramesAppended(Math.Max(_groupEnd, groupEndBefore));
        }

        return true;
    }

    // MPEG audio byte stream format §4: ID3v1 and ID3v2 tags and Icecast headers are consumed and ignored.
    // Returns their length, 0 when the bytes start something else, or -1 when too few bytes tell.
    private static int MetadataLength(ReadOnlySpan<byte> bytes, out bool complete)
    {
        complete = false;
        if (StartsWithPrefixOf(bytes, "ID3"u8))
        {
            if (bytes.Length < 10)
            {
                return -1;
            }

            int size = (bytes[6] << 21) | (bytes[7] << 14) | (bytes[8] << 7) | bytes[9];
            int length = 10 + size + ((bytes[5] & 0x10) != 0 ? 10 : 0);
            complete = bytes.Length >= length;
            return length;
        }

        if (StartsWithPrefixOf(bytes, "TAG"u8))
        {
            complete = bytes.Length >= 128;
            return bytes.Length < 3 ? -1 : 128;
        }

        if (StartsWithPrefixOf(bytes, "ICY "u8))
        {
            if (bytes.Length < 4)
            {
                return -1;
            }

            int end = bytes.IndexOf("\r\n\r\n"u8);
            if (end >= 0)
            {
                complete = true;
                return end + 4;
            }

            return bytes.Length > MaxIcecastHeader ? 0 : -1;
        }

        return 0;
    }

    // True when the bytes start with the prefix, or are a shorter start of it.
    private static bool StartsWithPrefixOf(ReadOnlySpan<byte> bytes, ReadOnlySpan<byte> prefix) =>
        bytes.Length >= prefix.Length ? bytes.StartsWith(prefix) : prefix.StartsWith(bytes);

    // §5.5.7 initialization segment received, for one frame header.
    private bool InitializationSegmentReceived(MediaSource source, MpegAudioFrameHeader header)
    {
        if (_firstHeader is { } first && !_pendingChangeType)
        {
            // Step 5: a later initialization segment must keep the codec. MPEG audio layers are distinct codecs.
            return first.Layer == header.Layer;
        }

        if (Video is not null)
        {
            return false;
        }

        _firstHeader = header;
        _pendingChangeType = false;
        if (ElementTrack is null)
        {
            source.AudioTrackReceived(this);
        }

        source.FirstFrameReceived(this, double.PositiveInfinity);
        return true;
    }

    // §5.5.8 coded frame processing for one MPEG audio frame. False on a decode error.
    private bool ProcessCodedFrame(MediaSource source, MpegAudioFrameHeader header, ReadOnlySpan<byte> frame)
    {
        double frameDuration = header.Duration;
        while (true)
        {
            double presentation = 0;
            if (_groupStart is { } groupStart)
            {
                _timestampOffset = groupStart - presentation;
                _groupEnd = groupStart;
                _needRandomAccessPoint = true;
                _groupStart = null;
            }

            presentation += _timestampOffset;
            double decode = presentation;
            if (_lastDecodeTimestamp is { } last && (decode < last || decode - last > 2 * _lastFrameDuration!.Value))
            {
                _groupStart = _groupEnd;
                _lastDecodeTimestamp = null;
                _lastFrameDuration = null;
                _highestEnd = null;
                _needRandomAccessPoint = true;
                continue;
            }

            double end = presentation + frameDuration;
            if (presentation < _appendWindowStart || end > _appendWindowEnd)
            {
                _needRandomAccessPoint = true;
                _timestampOffset = end;
                return true;
            }

            if (_needRandomAccessPoint)
            {
                // Every MPEG audio frame is a random access point. A new run of frames gets a new decoder.
                _needRandomAccessPoint = false;
                _decoder = null;
            }

            float[] samples;
            try
            {
                _decoder ??= _createDecoder();
                samples = _decoder(frame);
            }
            catch (InvalidDataException)
            {
                return false;
            }

            int expected = header.SamplesPerFrame * header.Channels;
            if (samples.Length > expected || samples.Length % header.Channels != 0)
            {
                return false;
            }

            // A decoder gives no samples for a Layer III frame whose bit reservoir is in frames before a
            // discontinuity. The frame still lasts its full length, as silence.
            if (samples.Length < expected)
            {
                Array.Resize(ref samples, expected);
            }

            RemoveOverlapped(presentation, end);
            Insert(new AudioSpan(presentation, new DecodedAudio(header.SampleRate, header.Channels, samples)));
            _lastDecodeTimestamp = decode;
            _lastFrameDuration = frameDuration;
            if (_highestEnd is null || end > _highestEnd)
            {
                _highestEnd = end;
            }

            if (end > _groupEnd)
            {
                _groupEnd = end;
            }

            _timestampOffset = end;
            return true;
        }
    }

    // §5.5.8 "remove existing coded frames in track buffer". Every audio frame is a random access point, so no
    // later frame depends on a removed one.
    private void RemoveOverlapped(double start, double end)
    {
        _audioSnapshot = null;
        double from = _highestEnd is { } highest && highest <= start ? highest : start;
        _frames.RemoveAll(f =>
        {
            bool overlaps = f.Start >= from && f.Start < end;
            if (overlaps)
            {
                _bufferedSamples -= f.Audio.Samples.Length;
            }

            return overlaps;
        });
    }

    private void Insert(AudioSpan frame)
    {
        int index = _frames.Count;
        while (index > 0 && _frames[index - 1].Start > frame.Start)
        {
            index--;
        }

        _frames.Insert(index, frame);
        _audioSnapshot = null;
        _bufferedSamples += frame.Audio.Samples.Length;
    }

    // §5.5.9 coded frame removal.
    private void RemoveFrames(double start, double end)
    {
        _audioSnapshot = null;
        _frames.RemoveAll(f =>
        {
            bool removed = f.Start >= start && f.Start < end;
            if (removed)
            {
                _bufferedSamples -= f.Audio.Samples.Length;
                if (_lastDecodeTimestamp is { } last && f.Start == last)
                {
                    _groupStart = _groupEnd;
                    _lastDecodeTimestamp = null;
                    _lastFrameDuration = null;
                    _highestEnd = null;
                    _needRandomAccessPoint = true;
                }
            }

            return removed;
        });

        if (_videoFrames.RemoveAll(f => f.Start >= start && f.Start < end) > 0)
        {
            PublishVideo();
        }
    }

    // §5.5.10 coded frame eviction: drop frames that end before the current playback position.
    private void EvictFrames(MediaSource source)
    {
        if (!BufferFull || source.ElementPosition is not { } position)
        {
            return;
        }

        _audioSnapshot = null;
        _frames.RemoveAll(f =>
        {
            bool evict = f.End <= position;
            if (evict)
            {
                _bufferedSamples -= f.Audio.Samples.Length;
            }

            return evict;
        });
        if (_videoFrames.RemoveAll(f => f.End <= position) > 0)
        {
            PublishVideo();
        }

        source.ElementChanged();
    }

    // §5.5.2 reset parser state. Complete frames were processed when they arrived, so only a partial one remains.
    private void ResetParserState()
    {
        _lastDecodeTimestamp = null;
        _lastFrameDuration = null;
        _highestEnd = null;
        _needRandomAccessPoint = true;
        _groupStart = Mode == AppendMode.Sequence ? _groupEnd : null;
        _input = [];
        _appendState = AppendState.WaitingForSegment;
    }

    // §5.5.3 append error.
    private void AppendError(MediaSource source)
    {
        ResetParserState();
        _running = Running.None;
        source.Queue(this, "error");
        source.Queue(this, "updateend");
        source.RunEndOfStream(EndOfStreamError.Decode);
    }
}
