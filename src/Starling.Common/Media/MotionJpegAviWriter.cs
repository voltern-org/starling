// SPDX-License-Identifier: Apache-2.0
using System.Buffers.Binary;

namespace Starling.Common.Media;

/// <summary>
/// Writes Motion JPEG video, and optionally 16-bit PCM audio, as a RIFF AVI file in pieces, so a recorder can hand
/// out the file while it grows. The concatenated pieces form the file. Frame <c>k</c> shows from
/// <c>k / FrameRate</c> seconds. The audio stream starts with the first frame.
/// </summary>
/// <remarks>
/// When the final <see cref="Take"/> is also the first one, the sizes and frame counts in the headers are exact. Otherwise the RIFF and movie list sizes say "to the end of the file", which readers that
/// stop at the end of the data accept. The file has no <c>idx1</c> index.
/// </remarks>
public sealed class MotionJpegAviWriter
{
    // RIFF size of a file whose end is unknown: readers clamp it to the data.
    private const uint OpenSize = 0x7FFF_FFF0;

    private readonly double _frameRate;
    private readonly PcmFormat? _audio;
    private readonly MemoryStream _pending = new();
    private int _width;
    private int _height;
    private bool _taken;
    private int _moviStart = -1;

    /// <summary>A writer for <paramref name="frameRate"/> frames per second, with an audio stream of
    /// <paramref name="audio"/> or none when it is null.</summary>
    public MotionJpegAviWriter(double frameRate, PcmFormat? audio)
    {
        if (!(frameRate > 0) || !double.IsFinite(frameRate))
        {
            throw new ArgumentOutOfRangeException(nameof(frameRate));
        }

        if (audio is { } format)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(format.SampleRate);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(format.Channels);
        }

        _frameRate = frameRate;
        _audio = audio;
    }

    /// <summary>The sample rate and channel count of an audio stream.</summary>
    public readonly record struct PcmFormat(int SampleRate, int Channels);

    /// <summary>The audio frames written, one sample per channel each.</summary>
    public long AudioFrameCount { get; private set; }

    /// <summary>The frames written, including repeated ones.</summary>
    public int FrameCount { get; private set; }

    /// <summary>
    /// Appends a frame of <paramref name="jpeg"/> data. The first frame fixes the size the headers give.
    /// <paramref name="width"/> and <paramref name="height"/> are its size in pixels.
    /// </summary>
    public void WriteFrame(ReadOnlySpan<byte> jpeg, int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        if (_moviStart < 0)
        {
            (_width, _height) = (width, height);
            WriteHeaders();
        }

        WriteChunk(jpeg);
    }

    /// <summary>Appends an empty frame, which repeats the frame before it. Does nothing before the first frame.
    /// </summary>
    public void RepeatFrame()
    {
        if (_moviStart >= 0)
        {
            WriteChunk([]);
        }
    }

    /// <summary>Appends <paramref name="interleaved"/> samples in -1 to 1, whole frames for the audio format, as
    /// 16-bit PCM. Does nothing before the first frame, where the audio stream starts.</summary>
    /// <exception cref="InvalidOperationException">The writer has no audio stream.</exception>
    public void WriteAudio(ReadOnlySpan<float> interleaved)
    {
        if (_audio is not { } format)
        {
            throw new InvalidOperationException("The writer has no audio stream.");
        }

        if (_moviStart < 0 || interleaved.IsEmpty)
        {
            return;
        }

        WriteTag("01wb"u8, (uint)(interleaved.Length * 2));
        Span<byte> pcm = stackalloc byte[2];
        foreach (var sample in interleaved)
        {
            BinaryPrimitives.WriteInt16LittleEndian(pcm, (short)Math.Round(Math.Clamp(sample, -1f, 1f) * short.MaxValue));
            _pending.Write(pcm);
        }

        AudioFrameCount += interleaved.Length / format.Channels;
    }

    /// <summary>The bytes written since the last call. Empty before the first frame. <paramref name="final"/>
    /// says that no frame follows.</summary>
    public byte[] Take(bool final)
    {
        var bytes = _pending.ToArray();
        if (final && !_taken && _moviStart >= 0)
        {
            // The whole file is in hand, so its sizes can be exact.
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4), (uint)(bytes.Length - 8));
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(_moviStart + 4), (uint)(bytes.Length - _moviStart - 8));
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(AvihOffset + 16), (uint)FrameCount);
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(StrhOffset + 32), (uint)FrameCount);
            if (_audio is not null)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(AudioStrhOffset + 32), (uint)AudioFrameCount);
            }
        }

        _taken |= _moviStart >= 0;
        _pending.SetLength(0);
        return bytes;
    }

    // Offsets of the avih and strh data in the headers WriteHeaders writes.
    private const int AvihOffset = 32;
    private const int StrhOffset = AvihOffset + 56 + 20;
    private const int AudioStrhOffset = StrhOffset + 56 + 8 + 40 + 20;
    private const int StrlSize = 4 + (8 + 56) + (8 + 40);
    private const int AudioStrlSize = 4 + (8 + 56) + (8 + 18);

    private void WriteHeaders()
    {
        var scale = 1000u;
        var rate = (uint)Math.Max(1, Math.Round(_frameRate * scale));
        Span<byte> avih = stackalloc byte[56];
        BinaryPrimitives.WriteUInt32LittleEndian(avih, (uint)Math.Round(1_000_000 / _frameRate));
        BinaryPrimitives.WriteUInt32LittleEndian(avih[24..], _audio is null ? 1u : 2u);
        BinaryPrimitives.WriteInt32LittleEndian(avih[32..], _width);
        BinaryPrimitives.WriteInt32LittleEndian(avih[36..], _height);

        Span<byte> strh = stackalloc byte[56];
        "vids"u8.CopyTo(strh);
        "MJPG"u8.CopyTo(strh[4..]);
        BinaryPrimitives.WriteUInt32LittleEndian(strh[20..], scale);
        BinaryPrimitives.WriteUInt32LittleEndian(strh[24..], rate);
        BinaryPrimitives.WriteUInt32LittleEndian(strh[40..], uint.MaxValue);
        BinaryPrimitives.WriteInt16LittleEndian(strh[52..], (short)Math.Min(_width, short.MaxValue));
        BinaryPrimitives.WriteInt16LittleEndian(strh[54..], (short)Math.Min(_height, short.MaxValue));

        // BITMAPINFOHEADER.
        Span<byte> strf = stackalloc byte[40];
        BinaryPrimitives.WriteUInt32LittleEndian(strf, 40);
        BinaryPrimitives.WriteInt32LittleEndian(strf[4..], _width);
        BinaryPrimitives.WriteInt32LittleEndian(strf[8..], _height);
        BinaryPrimitives.WriteUInt16LittleEndian(strf[12..], 1);
        BinaryPrimitives.WriteUInt16LittleEndian(strf[14..], 24);
        "MJPG"u8.CopyTo(strf[16..]);
        BinaryPrimitives.WriteUInt32LittleEndian(strf[20..], (uint)((long)_width * _height * 3));

        var hdrlSize = (uint)(4 + (8 + 56) + (8 + StrlSize) + (_audio is null ? 0 : 8 + AudioStrlSize));
        WriteTag("RIFF"u8, OpenSize);
        _pending.Write("AVI "u8);
        WriteTag("LIST"u8, hdrlSize);
        _pending.Write("hdrl"u8);
        WriteTag("avih"u8, 56);
        _pending.Write(avih);
        WriteTag("LIST"u8, StrlSize);
        _pending.Write("strl"u8);
        WriteTag("strh"u8, 56);
        _pending.Write(strh);
        WriteTag("strf"u8, 40);
        _pending.Write(strf);
        if (_audio is { } audio)
        {
            WriteAudioHeaders(audio);
        }

        _moviStart = (int)_pending.Length;
        WriteTag("LIST"u8, OpenSize);
        _pending.Write("movi"u8);
    }

    private void WriteAudioHeaders(PcmFormat audio)
    {
        var blockAlign = (uint)(audio.Channels * 2);

        // Time is length * scale / rate seconds, so the length counts audio frames.
        Span<byte> strh = stackalloc byte[56];
        "auds"u8.CopyTo(strh);
        BinaryPrimitives.WriteUInt32LittleEndian(strh[20..], blockAlign);
        BinaryPrimitives.WriteUInt32LittleEndian(strh[24..], (uint)audio.SampleRate * blockAlign);
        BinaryPrimitives.WriteUInt32LittleEndian(strh[40..], uint.MaxValue);
        BinaryPrimitives.WriteUInt32LittleEndian(strh[44..], blockAlign);

        // WAVEFORMATEX for integer PCM.
        Span<byte> strf = stackalloc byte[18];
        BinaryPrimitives.WriteUInt16LittleEndian(strf, 1);
        BinaryPrimitives.WriteUInt16LittleEndian(strf[2..], (ushort)audio.Channels);
        BinaryPrimitives.WriteUInt32LittleEndian(strf[4..], (uint)audio.SampleRate);
        BinaryPrimitives.WriteUInt32LittleEndian(strf[8..], (uint)audio.SampleRate * blockAlign);
        BinaryPrimitives.WriteUInt16LittleEndian(strf[12..], (ushort)blockAlign);
        BinaryPrimitives.WriteUInt16LittleEndian(strf[14..], 16);

        WriteTag("LIST"u8, AudioStrlSize);
        _pending.Write("strl"u8);
        WriteTag("strh"u8, 56);
        _pending.Write(strh);
        WriteTag("strf"u8, 18);
        _pending.Write(strf);
    }

    private void WriteChunk(ReadOnlySpan<byte> data)
    {
        WriteTag("00dc"u8, (uint)data.Length);
        _pending.Write(data);
        if ((data.Length & 1) != 0)
        {
            _pending.WriteByte(0);
        }

        FrameCount++;
    }

    private void WriteTag(ReadOnlySpan<byte> id, uint size)
    {
        Span<byte> header = stackalloc byte[8];
        id.CopyTo(header);
        BinaryPrimitives.WriteUInt32LittleEndian(header[4..], size);
        _pending.Write(header);
    }
}
