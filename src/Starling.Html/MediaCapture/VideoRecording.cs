// SPDX-License-Identifier: Apache-2.0
using Starling.Common.Image;
using Starling.Common.Media;

namespace Starling.Html.MediaCapture;

/// <summary>
/// MediaStream Recording: gathers the frames of one video track of a stream as Motion JPEG in AVI, with the samples
/// of an optional audio track as 16-bit PCM. Each frame the track adds is encoded as JPEG at once, in the slot its
/// time gives at the track's frame rate, or 30 frames per second without one. A gap repeats the frame before it,
/// and a frame that comes before its slot is dropped. The first frame after a pause takes the next slot. The audio
/// starts with the first frame and is read before each frame, at each rendering update and when data is taken.
/// The recording ends when all its tracks have ended. Every member runs on the page's script thread.
/// </summary>
public sealed class VideoRecording : MediaRecording
{
    private const double DefaultFrameRate = 30;

    // The longest gap a recording without audio repeats frames across. The rest of a longer gap is left out, as a
    // pause is, so an idle track or a jump in frame times cannot grow the file without bound.
    private const double MaxGapMilliseconds = 60_000;

    private readonly MediaStream _stream;
    private readonly MediaStreamTrack _track;
    private readonly AudioMediaStreamTrack? _audioTrack;
    private readonly Func<DecodedImage, byte[]> _encodeJpeg;
    private readonly MotionJpegAviWriter _writer;
    private readonly double _frameMs;
    private readonly int _maxRepeats;
    private double? _firstFrameMs;
    private double _pausedMs;
    private bool _paused;
    private bool _resync;
    private int _takenFrames;
    private long _takenAudioFrames;
    private readonly float[] _scratch = [];
    private long _audioPosition;
    private bool _videoLive = true;
    private bool _audioLive;

    private VideoRecording(MediaStream stream, MediaStreamTrack track, AudioMediaStreamTrack? audioTrack, Func<DecodedImage, byte[]> encodeJpeg)
    {
        _stream = stream;
        _track = track;
        _audioTrack = audioTrack;
        _encodeJpeg = encodeJpeg;
        var rate = track.Settings.FrameRate is { } settingsRate and > 0 ? settingsRate : DefaultFrameRate;
        _writer = new MotionJpegAviWriter(rate, audioTrack is null ? null : new MotionJpegAviWriter.PcmFormat(audioTrack.SampleRate, audioTrack.Channels));
        _frameMs = 1000 / rate;
        _maxRepeats = (int)Math.Max(1, Math.Round(MaxGapMilliseconds / _frameMs));
        stream.TracksChanged += OnTracksChanged;
        track.SourceEnded += OnVideoEnded;
        track.FrameAdded += OnFrame;
        if (audioTrack is not null)
        {
            _audioLive = true;
            _audioPosition = audioTrack.SourcePosition;
            _scratch = new float[4096 * audioTrack.Channels];
            audioTrack.SourceEnded += OnAudioEnded;
            audioTrack.Recordings.Add(this);
        }
    }

    /// <summary>Starts recording <paramref name="track"/>, a live video track of <paramref name="stream"/>, from
    /// its newest frame, and <paramref name="audioTrack"/>, a live audio track of the stream, when it is not null.
    /// <paramref name="startMs"/> is the event loop time in milliseconds at recording start.
    /// <paramref name="encodeJpeg"/> encodes a frame as JPEG.</summary>
    public static VideoRecording Start(MediaStream stream, MediaStreamTrack track, AudioMediaStreamTrack? audioTrack,
        double startMs, Func<DecodedImage, byte[]> encodeJpeg)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(track);
        ArgumentNullException.ThrowIfNull(encodeJpeg);
        var recording = new VideoRecording(stream, track, audioTrack, encodeJpeg);
        if (track.Frame is { } current)
        {
            recording.Record(current with { TimestampMs = startMs });
        }

        return recording;
    }

    public override string DefaultMimeType => _audioTrack is null ? "video/x-msvideo;codecs=mjpeg" : "video/x-msvideo;codecs=\"mjpeg,pcm\"";

    public override bool Paused
    {
        get => _paused;
        set
        {
            _resync |= _paused && !value;
            _paused = value;
        }
    }

    // The longer of the two streams, so a slice still ends after one of the tracks has ended.
    public override double ChunkMilliseconds => Math.Max((_writer.FrameCount - _takenFrames) * _frameMs, AudioMilliseconds(_writer.AudioFrameCount - _takenAudioFrames));

    public override double TakenMilliseconds => Math.Max(_takenFrames * _frameMs, AudioMilliseconds(_takenAudioFrames));

    /// <summary>Reads the audio captured since the last read. Frames arrive as the video track adds them.</summary>
    public override void Pull()
    {
        if (_audioTrack is null || !_audioLive)
        {
            return;
        }

        var added = false;
        while (_audioTrack.ReadFrom(ref _audioPosition, _scratch) is var count and > 0)
        {
            // Samples before the first frame and while paused are left out.
            if (!_paused && _writer.FrameCount > 0)
            {
                _writer.WriteAudio(_scratch.AsSpan(0, count));
                added = true;
            }
        }

        if (added)
        {
            OnGathered();
        }
    }

    public override byte[] TakeChunk(bool last)
    {
        Pull();
        _takenFrames = _writer.FrameCount;
        _takenAudioFrames = _writer.AudioFrameCount;
        return _writer.Take(last);
    }

    public override void Stop()
    {
        Pull();
        Detach();
    }

    private double AudioMilliseconds(long frames) => _audioTrack is null ? 0 : frames * 1000.0 / _audioTrack.SampleRate;

    private void OnFrame(MediaStreamTrack track, VideoTrackFrame frame)
    {
        if (_videoLive && !_paused)
        {
            Record(frame);
        }
    }

    private void Record(VideoTrackFrame frame)
    {
        _firstFrameMs ??= frame.TimestampMs;
        if (_resync)
        {
            _pausedMs = frame.TimestampMs - _firstFrameMs.Value - (_writer.FrameCount * _frameMs);
            _resync = false;
        }

        var slot = (int)Math.Round((frame.TimestampMs - _firstFrameMs.Value - _pausedMs) / _frameMs);
        if (slot < _writer.FrameCount)
        {
            return;
        }

        // With audio, the samples fill the gap, so the frames keep their times.
        if (_audioTrack is null && slot - _writer.FrameCount > _maxRepeats)
        {
            _pausedMs += (slot - _writer.FrameCount - _maxRepeats) * _frameMs;
            slot = _writer.FrameCount + _maxRepeats;
        }

        // The audio captured before this frame goes before it.
        Pull();
        while (_writer.FrameCount < slot)
        {
            _writer.RepeatFrame();
        }

        _writer.WriteFrame(_encodeJpeg(frame.Image), frame.Image.Width, frame.Image.Height);
        OnGathered();
    }

    private void Detach()
    {
        _stream.TracksChanged -= OnTracksChanged;
        DetachVideo();
        DetachAudio();
    }

    private void DetachVideo()
    {
        _videoLive = false;
        _track.SourceEnded -= OnVideoEnded;
        _track.FrameAdded -= OnFrame;
    }

    private void DetachAudio()
    {
        _audioLive = false;
        if (_audioTrack is not null)
        {
            _audioTrack.SourceEnded -= OnAudioEnded;
            _audioTrack.Recordings.Remove(this);
        }
    }

    private void OnTracksChanged()
    {
        Detach();
        OnTrackSetChanged();
    }

    private void OnVideoEnded()
    {
        DetachVideo();
        EndWhenAllEnded();
    }

    private void OnAudioEnded()
    {
        Pull();
        DetachAudio();
        EndWhenAllEnded();
    }

    private void EndWhenAllEnded()
    {
        if (!_videoLive && !_audioLive)
        {
            Detach();
            OnTrackEnded();
        }
    }
}
