// SPDX-License-Identifier: Apache-2.0
using System.Buffers.Binary;

namespace Starling.Html.MediaCapture;

/// <summary>
/// MediaStream Recording: gathers the samples of one microphone track of a stream as a 16-bit PCM WAVE file. The
/// recording reads the source with its own cursor, from the samples pushed after it starts, at each rendering
/// update and when data is taken. A disabled track records silence. Every member runs on the page's script thread.
/// </summary>
public sealed class MicrophoneRecording
{
    private const int HeaderBytes = 44;

    // A WAVE size field that a streaming writer leaves open. Decoders read the data that follows.
    private const uint OpenSize = uint.MaxValue;

    private readonly MediaStream _stream;
    private readonly MicrophoneMediaStreamTrack _track;
    private readonly MemoryStream _chunk = new();
    private readonly float[] _scratch;
    private readonly byte[] _pcm;
    private long _position;
    private bool _headerTaken;
    private bool _gathering = true;

    private MicrophoneRecording(MediaStream stream, MicrophoneMediaStreamTrack track)
    {
        _stream = stream;
        _track = track;
        _position = track.SourcePosition;
        _scratch = new float[4096 * track.Channels];
        _pcm = new byte[_scratch.Length * 2];
        stream.TracksChanged += OnTracksChanged;
        track.SourceEnded += OnTrackEnded;
        track.Recordings.Add(this);
    }

    /// <summary>Starts recording <paramref name="track"/>, a live track of <paramref name="stream"/>.</summary>
    public static MicrophoneRecording Start(MediaStream stream, MicrophoneMediaStreamTrack track)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(track);
        return new MicrophoneRecording(stream, track);
    }

    public int SampleRate => _track.SampleRate;

    public int Channels => _track.Channels;

    /// <summary>While true, the recording reads and drops the source's samples, so the file has no gap to fill.</summary>
    public bool Paused { get; set; }

    /// <summary>The frames in the data not yet taken.</summary>
    public long ChunkFrames { get; private set; }

    /// <summary>The frames already taken, which place the next chunk on the recording's timeline.</summary>
    public long TakenFrames { get; private set; }

    /// <summary>Runs after a read adds frames, also inside <see cref="TakeChunk"/>. A handler must not take data
    /// synchronously, or the data the caller takes is empty.</summary>
    public event Action? Gathered;

    /// <summary>Runs once when a track joins or leaves the stream. The recording then gathers nothing.</summary>
    public event Action? TrackSetChanged;

    /// <summary>Runs once when the recorded track ends. The recording then gathers nothing.</summary>
    public event Action? TrackEnded;

    /// <summary>Reads the samples captured since the last read, then raises <see cref="Gathered"/> when it added frames.</summary>
    public void Pull()
    {
        if (!_gathering)
        {
            return;
        }

        var added = 0L;
        while (_track.ReadFrom(ref _position, _scratch) is var count and > 0)
        {
            if (Paused)
            {
                continue;
            }

            for (var i = 0; i < count; i++)
            {
                BinaryPrimitives.WriteInt16LittleEndian(_pcm.AsSpan(i * 2), (short)Math.Round(Math.Clamp(_scratch[i], -1f, 1f) * short.MaxValue));
            }

            _chunk.Write(_pcm, 0, count * 2);

            added += count / Channels;
        }

        ChunkFrames += added;
        if (added > 0)
        {
            Gathered?.Invoke();
        }
    }

    /// <summary>Returns the data gathered since the last call and starts a new chunk. The first chunk begins with
    /// the WAVE header. Its sizes are exact when <paramref name="last"/> is true, and left open otherwise, so the
    /// chunks of a recording join into one playable file.</summary>
    public byte[] TakeChunk(bool last)
    {
        Pull();
        var data = _chunk.ToArray();
        _chunk.SetLength(0);
        TakenFrames += ChunkFrames;
        ChunkFrames = 0;
        if (_headerTaken)
        {
            return data;
        }

        _headerTaken = true;
        var bytes = new byte[HeaderBytes + data.Length];
        WriteHeader(bytes, last ? (uint)data.Length : OpenSize);
        data.CopyTo(bytes.AsSpan(HeaderBytes));
        return bytes;
    }

    /// <summary>Stops gathering after a last read. Taking data still works.</summary>
    public void Stop()
    {
        Pull();
        Detach();
    }

    private void WriteHeader(Span<byte> header, uint dataBytes)
    {
        var blockAlign = (ushort)(Channels * 2);
        "RIFF"u8.CopyTo(header);
        BinaryPrimitives.WriteUInt32LittleEndian(header[4..], dataBytes == OpenSize ? OpenSize : dataBytes + HeaderBytes - 8);
        "WAVEfmt "u8.CopyTo(header[8..]);
        BinaryPrimitives.WriteUInt32LittleEndian(header[16..], 16);
        BinaryPrimitives.WriteUInt16LittleEndian(header[20..], 1);
        BinaryPrimitives.WriteUInt16LittleEndian(header[22..], (ushort)Channels);
        BinaryPrimitives.WriteUInt32LittleEndian(header[24..], (uint)SampleRate);
        BinaryPrimitives.WriteUInt32LittleEndian(header[28..], (uint)(SampleRate * blockAlign));
        BinaryPrimitives.WriteUInt16LittleEndian(header[32..], blockAlign);
        BinaryPrimitives.WriteUInt16LittleEndian(header[34..], 16);
        "data"u8.CopyTo(header[36..]);
        BinaryPrimitives.WriteUInt32LittleEndian(header[40..], dataBytes);
    }

    private void Detach()
    {
        _gathering = false;
        _stream.TracksChanged -= OnTracksChanged;
        _track.SourceEnded -= OnTrackEnded;
        _track.Recordings.Remove(this);
    }

    private void OnTracksChanged()
    {
        Detach();
        TrackSetChanged?.Invoke();
    }

    private void OnTrackEnded()
    {
        Detach();
        TrackEnded?.Invoke();
    }
}
