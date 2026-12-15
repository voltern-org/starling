// SPDX-License-Identifier: Apache-2.0
using System.Buffers.Binary;
using System.Text;
using Starling.Common.Media;

namespace Starling.Codecs;

/// <summary>
/// A Motion JPEG video track from an AVI file: one complete JPEG image per frame at a constant frame rate.
/// Frame <c>k</c> shows from <c>k * FrameDuration</c> seconds until the next frame starts.
/// </summary>
public sealed class MotionJpegTrack
{
    internal MotionJpegTrack(int width, int height, double frameDuration, ReadOnlyMemory<byte>[] frames)
    {
        Width = width;
        Height = height;
        FrameDuration = frameDuration;
        Frames = frames;
    }

    /// <summary>The frame width in pixels from the stream format.</summary>
    public int Width { get; }

    /// <summary>The frame height in pixels from the stream format.</summary>
    public int Height { get; }

    /// <summary>The seconds each frame shows.</summary>
    public double FrameDuration { get; }

    /// <summary>The JPEG data of each frame, in presentation order. A dropped frame repeats the data of the frame
    /// before it. The memory slices the demuxed file.</summary>
    public IReadOnlyList<ReadOnlyMemory<byte>> Frames { get; }

    /// <summary>The track length in seconds.</summary>
    public double Duration => Frames.Count * FrameDuration;

    /// <summary>The frame count that the stream header's <c>dwLength</c> declares, or 0 when it declares none.
    /// A truncated file has fewer frames.</summary>
    public int DeclaredFrameCount { get; init; }

    /// <summary>The <c>WAVEFORMATEX</c> of the file's first audio stream, or empty without one.</summary>
    public ReadOnlyMemory<byte> AudioFormat { get; init; }

    /// <summary>The audio stream's data chunks in file order. The memory slices the demuxed file.</summary>
    public IReadOnlyList<ReadOnlyMemory<byte>> AudioChunks { get; init; } = [];
}

/// <summary>
/// Reads Motion JPEG video from AVI files (the Microsoft RIFF AVI format, with OpenDML <c>AVIX</c> extensions).
/// Only the first video stream is read, and it must use the <c>MJPG</c> compression. The first audio stream is kept
/// for <see cref="AviDemuxer.DecodeAudio"/>.
/// </summary>
public static class AviDemuxer
{
    // Frames per resource. An hour at 60 fps fits.
    internal const int MaxFrames = 216_000;

    private const int MaxSide = 16_384;

    /// <summary>Whether <paramref name="bytes"/> starts with the RIFF AVI signature.</summary>
    public static bool IsAvi(ReadOnlySpan<byte> bytes)
        => bytes.Length >= 12 && bytes[..4].SequenceEqual("RIFF"u8) && bytes.Slice(8, 4).SequenceEqual("AVI "u8);

    /// <summary>Reads the first video stream of an AVI file. A truncated movie list keeps its complete frames.</summary>
    /// <exception cref="MediaDecodeException">The file is not AVI, has no Motion JPEG video stream or no frame.</exception>
    public static MotionJpegTrack DemuxMotionJpeg(ReadOnlyMemory<byte> file)
    {
        var bytes = file.Span;
        if (!IsAvi(bytes))
        {
            throw new MediaDecodeException("Not an AVI file.");
        }

        var reader = new MotionJpegReader();
        reader.Read(file);
        if (!reader.HasVideo)
        {
            throw new MediaDecodeException("The AVI file has no Motion JPEG video stream.");
        }

        if (reader.FrameCount == 0)
        {
            throw new MediaDecodeException("The AVI video stream has no frame.");
        }

        var frames = new ReadOnlyMemory<byte>[reader.FrameCount];
        for (var i = 0; i < frames.Length; i++)
        {
            frames[i] = reader.Frame(i);
        }

        return new MotionJpegTrack(reader.Width, reader.Height, reader.FrameDuration, frames)
        {
            AudioFormat = reader.AudioFormat,
            AudioChunks = reader.AudioChunks,
            DeclaredFrameCount = reader.DeclaredFrameCount,
        };
    }

    /// <summary>Decodes the track's audio stream, which must hold PCM or IEEE float samples as a WAVE file does.
    /// The stream starts with the video.</summary>
    /// <param name="track">The demuxed track.</param>
    /// <param name="maxSamples">The most samples, counted across all channels, that the result may hold.</param>
    /// <exception cref="MediaDecodeException">The file has no audio stream, its encoding is not supported, or it holds
    /// more than <paramref name="maxSamples"/> samples.</exception>
    public static DecodedAudio DecodeAudio(MotionJpegTrack track, long maxSamples)
    {
        ArgumentNullException.ThrowIfNull(track);
        if (track.AudioFormat.IsEmpty)
        {
            throw new MediaDecodeException("The AVI file has no audio stream.");
        }

        long length = 0;
        foreach (var chunk in track.AudioChunks)
        {
            length += chunk.Length;
        }

        if (length > Array.MaxLength)
        {
            throw new MediaDecodeException("The AVI audio stream is too large.");
        }

        var data = new byte[length];
        var offset = 0;
        foreach (var chunk in track.AudioChunks)
        {
            chunk.Span.CopyTo(data.AsSpan(offset));
            offset += chunk.Length;
        }

        return WavDecoder.DecodePcm(track.AudioFormat.Span, data, maxSamples);
    }

    /// <summary>
    /// The frame as a complete JPEG image. Motion JPEG frames may omit the Huffman tables and rely on the
    /// standard tables (OpenDML Motion JPEG, from ISO/IEC 10918-1 Annex K.3). Such a frame gets them before its
    /// first scan, in a new buffer.
    /// </summary>
    public static ReadOnlyMemory<byte> CompleteJpeg(ReadOnlyMemory<byte> frame)
    {
        var bytes = frame.Span;
        if (bytes.Length < 4 || bytes[0] != 0xFF || bytes[1] != 0xD8)
        {
            return frame;
        }

        var offset = 2;
        while (offset <= bytes.Length - 4 && bytes[offset] == 0xFF)
        {
            var marker = bytes[offset + 1];
            if (marker == 0xFF)
            {
                offset++;
                continue;
            }

            if (marker == 0xC4)
            {
                return frame;
            }

            if (marker == 0xDA)
            {
                var complete = new byte[bytes.Length + StandardHuffmanTables.Length + 4];
                bytes[..offset].CopyTo(complete);
                complete[offset] = 0xFF;
                complete[offset + 1] = 0xC4;
                BinaryPrimitives.WriteUInt16BigEndian(complete.AsSpan(offset + 2), (ushort)(StandardHuffmanTables.Length + 2));
                StandardHuffmanTables.CopyTo(complete.AsSpan(offset + 4));
                bytes[offset..].CopyTo(complete.AsSpan(offset + 4 + StandardHuffmanTables.Length));
                return complete;
            }

            offset += 2 + BinaryPrimitives.ReadUInt16BigEndian(bytes[(offset + 2)..]);
        }

        return frame;
    }

    internal static void ReadHeaderList(ReadOnlyMemory<byte> memory, Streams streams)
    {
        var list = memory.Span;
        double microsecondsPerFrame = 0;
        var streamIndex = 0;
        var offset = 0;
        while (offset <= list.Length - 8)
        {
            var id = list.Slice(offset, 4);
            var end = Math.Min(ChunkEnd(list, offset), list.Length);
            if (id.SequenceEqual("avih"u8) && end - offset >= 12)
            {
                microsecondsPerFrame = BinaryPrimitives.ReadUInt32LittleEndian(list[(offset + 8)..]);
            }
            else if (id.SequenceEqual("LIST"u8) && end - offset >= 12 && list.Slice(offset + 8, 4).SequenceEqual("strl"u8))
            {
                ReadStream(memory[(offset + 12)..end], streamIndex, microsecondsPerFrame, streams);
                streamIndex++;
            }

            offset = Pad(end);
        }
    }

    private static void ReadStream(ReadOnlyMemory<byte> memory, int streamIndex, double microsecondsPerFrame, Streams streams)
    {
        var list = memory.Span;
        ReadOnlySpan<byte> streamHeader = default;
        ReadOnlyMemory<byte> formatMemory = default;
        var offset = 0;
        while (offset <= list.Length - 8)
        {
            var end = Math.Min(ChunkEnd(list, offset), list.Length);
            if (list.Slice(offset, 4).SequenceEqual("strh"u8))
            {
                streamHeader = list[(offset + 8)..end];
            }
            else if (list.Slice(offset, 4).SequenceEqual("strf"u8))
            {
                formatMemory = memory[(offset + 8)..end];
            }

            offset = Pad(end);
        }

        var format = formatMemory.Span;
        var digits = (uint)('0' + (streamIndex / 10 % 10)) | ((uint)('0' + (streamIndex % 10)) << 8);
        if (streamHeader.Length >= 4 && streamHeader[..4].SequenceEqual("auds"u8))
        {
            streams.Audio ??= new AudioStream(digits, formatMemory);
            return;
        }

        if (streamHeader.Length < 36 || !streamHeader[..4].SequenceEqual("vids"u8) || streams.Video is not null)
        {
            return;
        }

        if (format.Length < 20 || !IsMotionJpeg(format.Slice(16, 4)))
        {
            throw new MediaDecodeException("The AVI video stream does not use Motion JPEG.");
        }

        var width = BinaryPrimitives.ReadInt32LittleEndian(format[4..]);
        var height = Math.Abs(BinaryPrimitives.ReadInt32LittleEndian(format[8..]));
        if (width is <= 0 or > MaxSide || height is <= 0 or > MaxSide)
        {
            throw new MediaDecodeException("The AVI video stream has an invalid frame size.");
        }

        var scale = BinaryPrimitives.ReadUInt32LittleEndian(streamHeader[20..]);
        var rate = BinaryPrimitives.ReadUInt32LittleEndian(streamHeader[24..]);
        var frameDuration = scale > 0 && rate > 0 ? (double)scale / rate : microsecondsPerFrame / 1_000_000;
        if (!(frameDuration > 0) || !double.IsFinite(frameDuration))
        {
            throw new MediaDecodeException("The AVI video stream has no frame rate.");
        }

        var length = BinaryPrimitives.ReadUInt32LittleEndian(streamHeader[32..]);
        streams.Video = new Header(width, height, frameDuration, digits, length <= MaxFrames ? (int)length : 0);
    }

    private static bool IsMotionJpeg(ReadOnlySpan<byte> compression)
        => Ascii.EqualsIgnoreCase(compression, "MJPG"u8);

    // The end of a chunk's data, clamped to the buffer.
    private static int ChunkEnd(ReadOnlySpan<byte> bytes, int offset)
    {
        var size = BinaryPrimitives.ReadUInt32LittleEndian(bytes[(offset + 4)..]);
        return (int)Math.Min(offset + 8L + size, bytes.Length);
    }

    // RIFF chunks start on even offsets.
    private static int Pad(int offset) => offset + (offset & 1);

    internal static uint LittleEndian(ReadOnlySpan<byte> fourCc) => BinaryPrimitives.ReadUInt32LittleEndian(fourCc);

    internal readonly record struct Header(int Width, int Height, double FrameDuration, uint FrameChunk, int DeclaredFrames);

    internal readonly record struct AudioStream(uint Chunk, ReadOnlyMemory<byte> Format);

    // The streams that the header list declares.
    internal sealed class Streams
    {
        public Header? Video { get; set; }

        public AudioStream? Audio { get; set; }
    }

    // ISO/IEC 10918-1 Annex K.3: DC and AC tables for luminance (class/id 0x00, 0x10) and chrominance (0x01, 0x11).
    private static ReadOnlySpan<byte> StandardHuffmanTables =>
    [
        0x00, 0x00, 0x01, 0x05, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
        0x00, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08, 0x09, 0x0A, 0x0B, 0x10, 0x00, 0x02, 0x01, 0x03,
        0x03, 0x02, 0x04, 0x03, 0x05, 0x05, 0x04, 0x04, 0x00, 0x00, 0x01, 0x7D, 0x01, 0x02, 0x03, 0x00, 0x04,
        0x11, 0x05, 0x12, 0x21, 0x31, 0x41, 0x06, 0x13, 0x51, 0x61, 0x07, 0x22, 0x71, 0x14, 0x32, 0x81, 0x91,
        0xA1, 0x08, 0x23, 0x42, 0xB1, 0xC1, 0x15, 0x52, 0xD1, 0xF0, 0x24, 0x33, 0x62, 0x72, 0x82, 0x09, 0x0A,
        0x16, 0x17, 0x18, 0x19, 0x1A, 0x25, 0x26, 0x27, 0x28, 0x29, 0x2A, 0x34, 0x35, 0x36, 0x37, 0x38, 0x39,
        0x3A, 0x43, 0x44, 0x45, 0x46, 0x47, 0x48, 0x49, 0x4A, 0x53, 0x54, 0x55, 0x56, 0x57, 0x58, 0x59, 0x5A,
        0x63, 0x64, 0x65, 0x66, 0x67, 0x68, 0x69, 0x6A, 0x73, 0x74, 0x75, 0x76, 0x77, 0x78, 0x79, 0x7A, 0x83,
        0x84, 0x85, 0x86, 0x87, 0x88, 0x89, 0x8A, 0x92, 0x93, 0x94, 0x95, 0x96, 0x97, 0x98, 0x99, 0x9A, 0xA2,
        0xA3, 0xA4, 0xA5, 0xA6, 0xA7, 0xA8, 0xA9, 0xAA, 0xB2, 0xB3, 0xB4, 0xB5, 0xB6, 0xB7, 0xB8, 0xB9, 0xBA,
        0xC2, 0xC3, 0xC4, 0xC5, 0xC6, 0xC7, 0xC8, 0xC9, 0xCA, 0xD2, 0xD3, 0xD4, 0xD5, 0xD6, 0xD7, 0xD8, 0xD9,
        0xDA, 0xE1, 0xE2, 0xE3, 0xE4, 0xE5, 0xE6, 0xE7, 0xE8, 0xE9, 0xEA, 0xF1, 0xF2, 0xF3, 0xF4, 0xF5, 0xF6,
        0xF7, 0xF8, 0xF9, 0xFA, 0x01, 0x00, 0x03, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x00,
        0x00, 0x00, 0x00, 0x00, 0x00, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08, 0x09, 0x0A, 0x0B, 0x11,
        0x00, 0x02, 0x01, 0x02, 0x04, 0x04, 0x03, 0x04, 0x07, 0x05, 0x04, 0x04, 0x00, 0x01, 0x02, 0x77, 0x00,
        0x01, 0x02, 0x03, 0x11, 0x04, 0x05, 0x21, 0x31, 0x06, 0x12, 0x41, 0x51, 0x07, 0x61, 0x71, 0x13, 0x22,
        0x32, 0x81, 0x08, 0x14, 0x42, 0x91, 0xA1, 0xB1, 0xC1, 0x09, 0x23, 0x33, 0x52, 0xF0, 0x15, 0x62, 0x72,
        0xD1, 0x0A, 0x16, 0x24, 0x34, 0xE1, 0x25, 0xF1, 0x17, 0x18, 0x19, 0x1A, 0x26, 0x27, 0x28, 0x29, 0x2A,
        0x35, 0x36, 0x37, 0x38, 0x39, 0x3A, 0x43, 0x44, 0x45, 0x46, 0x47, 0x48, 0x49, 0x4A, 0x53, 0x54, 0x55,
        0x56, 0x57, 0x58, 0x59, 0x5A, 0x63, 0x64, 0x65, 0x66, 0x67, 0x68, 0x69, 0x6A, 0x73, 0x74, 0x75, 0x76,
        0x77, 0x78, 0x79, 0x7A, 0x82, 0x83, 0x84, 0x85, 0x86, 0x87, 0x88, 0x89, 0x8A, 0x92, 0x93, 0x94, 0x95,
        0x96, 0x97, 0x98, 0x99, 0x9A, 0xA2, 0xA3, 0xA4, 0xA5, 0xA6, 0xA7, 0xA8, 0xA9, 0xAA, 0xB2, 0xB3, 0xB4,
        0xB5, 0xB6, 0xB7, 0xB8, 0xB9, 0xBA, 0xC2, 0xC3, 0xC4, 0xC5, 0xC6, 0xC7, 0xC8, 0xC9, 0xCA, 0xD2, 0xD3,
        0xD4, 0xD5, 0xD6, 0xD7, 0xD8, 0xD9, 0xDA, 0xE2, 0xE3, 0xE4, 0xE5, 0xE6, 0xE7, 0xE8, 0xE9, 0xEA, 0xF2,
        0xF3, 0xF4, 0xF5, 0xF6, 0xF7, 0xF8, 0xF9, 0xFA,
    ];
}

/// <summary>
/// Reads Motion JPEG video from an AVI file while the file arrives. Each <see cref="Read"/> call parses only the
/// bytes after the last complete chunk that earlier calls parsed, so the total work grows linearly with the file.
/// It reads the chunks that <see cref="AviDemuxer.DemuxMotionJpeg"/> reads, in the same way. One thread calls
/// <see cref="Read"/>; any thread may call <see cref="Frame"/> for an index below <see cref="FrameCount"/>.
/// </summary>
public sealed class MotionJpegReader
{
    private readonly AviDemuxer.Streams _streams = new();
    private readonly List<ReadOnlyMemory<byte>> _audioChunks = [];

    // The RIFF and LIST chunks that hold the read position, outermost first. Limit bounds their children; Next is
    // where reading continues after them.
    private readonly List<(long Limit, long Next)> _open = [];
    private ReadOnlyMemory<byte>[] _frames = new ReadOnlyMemory<byte>[16];
    private volatile int _frameCount;
    private int _leadingDropped;
    private long _offset;
    private bool _checked;
    private bool _done;

    /// <summary>True once the header list declared a Motion JPEG video stream.</summary>
    public bool HasVideo => _streams.Video is not null;

    /// <summary>True once the header list declared an audio stream.</summary>
    public bool HasAudio => _streams.Audio is not null;

    /// <summary>The frame width in pixels, or 0 before the header list.</summary>
    public int Width => _streams.Video?.Width ?? 0;

    /// <summary>The frame height in pixels, or 0 before the header list.</summary>
    public int Height => _streams.Video?.Height ?? 0;

    /// <summary>The seconds each frame shows, or 0 before the header list.</summary>
    public double FrameDuration => _streams.Video?.FrameDuration ?? 0;

    /// <summary>The frame count that the stream header's <c>dwLength</c> declares, or 0 when it declares none.</summary>
    public int DeclaredFrameCount => _streams.Video?.DeclaredFrames ?? 0;

    /// <summary>The <c>WAVEFORMATEX</c> of the first audio stream, or empty without one.</summary>
    public ReadOnlyMemory<byte> AudioFormat => _streams.Audio?.Format ?? ReadOnlyMemory<byte>.Empty;

    /// <summary>The audio stream's complete data chunks so far, in file order. Read on the thread that reads.</summary>
    public IReadOnlyList<ReadOnlyMemory<byte>> AudioChunks => _audioChunks;

    /// <summary>The complete frames so far. Dropped frames at the start count once the first frame arrives.</summary>
    public int FrameCount => _frameCount;

    /// <summary>The JPEG data of frame <paramref name="index"/>. A dropped frame repeats the frame before it, or the
    /// first frame at the start. The memory slices the buffer passed to <see cref="Read"/>.</summary>
    public ReadOnlyMemory<byte> Frame(int index)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)index, (uint)_frameCount, nameof(index));
        return Volatile.Read(ref _frames)[index];
    }

    /// <summary>Parses the chunks that became complete since the last call.</summary>
    /// <param name="received">The file from its first byte, as far as it has arrived. Each call passes at least the
    /// bytes of the call before, with the same content.</param>
    /// <exception cref="MediaDecodeException">The file is not AVI, its video stream is not Motion JPEG or has an
    /// invalid size or rate, or it has too many frames.</exception>
    public void Read(ReadOnlyMemory<byte> received)
    {
        var bytes = received.Span;
        if (!_checked)
        {
            if (bytes.Length < 12)
            {
                return;
            }

            if (!AviDemuxer.IsAvi(bytes))
            {
                throw new MediaDecodeException("Not an AVI file.");
            }

            _checked = true;
        }

        while (!_done)
        {
            while (_open.Count > 0 && _offset >= _open[^1].Limit)
            {
                _offset = _open[^1].Next;
                _open.RemoveAt(_open.Count - 1);
            }

            var limit = _open.Count > 0 ? _open[^1].Limit : long.MaxValue;
            if (_offset > limit - 8)
            {
                _offset = limit;
                continue;
            }

            if (_offset + 8 > bytes.Length)
            {
                return;
            }

            var at = (int)_offset;
            var id = bytes.Slice(at, 4);
            var end = _offset + 8 + BinaryPrimitives.ReadUInt32LittleEndian(bytes[(at + 4)..]);
            var next = end + (end & 1);
            switch (_open.Count)
            {
                case 0:
                    if (!ReadTopLevel(bytes, id, end, next))
                    {
                        return;
                    }

                    break;
                case 1:
                    if (!ReadRiffChild(received, id, end, next, limit))
                    {
                        return;
                    }

                    break;
                default:
                    if (!ReadMovieChild(received, end, next, limit))
                    {
                        return;
                    }

                    break;
            }
        }
    }

    // The first RIFF holds the headers. OpenDML files continue the movie in RIFF 'AVIX' lists after it. Returns false
    // to wait for more data.
    private bool ReadTopLevel(ReadOnlySpan<byte> bytes, ReadOnlySpan<byte> id, long end, long next)
    {
        if (!id.SequenceEqual("RIFF"u8))
        {
            _done = true;
            return true;
        }

        if (_offset + 12 > bytes.Length)
        {
            return false;
        }

        if (_offset == 0 || bytes.Slice((int)_offset + 8, 4).SequenceEqual("AVIX"u8))
        {
            _open.Add((end, next));
            _offset += 12;
        }
        else
        {
            _offset = next;
        }

        return true;
    }

    // Returns false to wait for more data.
    private bool ReadRiffChild(ReadOnlyMemory<byte> received, ReadOnlySpan<byte> id, long end, long next, long limit)
    {
        var bytes = received.Span;
        if (!id.SequenceEqual("LIST"u8) || _offset > limit - 12)
        {
            _offset = next;
            return true;
        }

        if (_offset + 12 > bytes.Length)
        {
            return false;
        }

        var type = bytes.Slice((int)_offset + 8, 4);
        var listEnd = Math.Min(end, limit);
        if (type.SequenceEqual("hdrl"u8) && _streams.Video is null)
        {
            if (listEnd > bytes.Length)
            {
                return false;
            }

            AviDemuxer.ReadHeaderList(received[((int)_offset + 12)..(int)listEnd], _streams);
            _offset = next;
        }
        else if ((type.SequenceEqual("movi"u8) || type.SequenceEqual("rec "u8)) && _streams.Video is not null)
        {
            _open.Add((listEnd, next));
            _offset += 12;
        }
        else
        {
            _offset = next;
        }

        return true;
    }

    // Returns false to wait for more data.
    private bool ReadMovieChild(ReadOnlyMemory<byte> received, long end, long next, long limit)
    {
        if (end > limit)
        {
            // A chunk that overruns its list ends the list.
            _offset = limit;
            return true;
        }

        var at = (int)_offset;
        var id = BinaryPrimitives.ReadUInt32LittleEndian(received.Span[at..]);
        var video = _streams.Video!.Value;
        if (id == AviDemuxer.LittleEndian("LIST"u8) && end - _offset >= 12)
        {
            _open.Add((end, next));
            _offset += 12;
            return true;
        }

        var frame = (id & 0xFFFF) == (video.FrameChunk & 0xFFFF) && (id >> 16) is 0x6364 or 0x6264;
        var audio = _streams.Audio is { } stream && (id & 0xFFFF) == (stream.Chunk & 0xFFFF) && (id >> 16) == 0x6277;
        if (frame || audio)
        {
            if (end > received.Length)
            {
                return false;
            }

            var data = received.Slice(at + 8, (int)(end - _offset - 8));
            if (frame)
            {
                AddFrame(data);
            }
            else
            {
                _audioChunks.Add(data);
            }
        }

        _offset = next;
        return true;
    }

    // A dropped frame is an empty chunk: it repeats the frame before it, or the first frame at the start.
    private void AddFrame(ReadOnlyMemory<byte> data)
    {
        if (_frameCount + _leadingDropped == AviDemuxer.MaxFrames)
        {
            throw new MediaDecodeException("The AVI file has too many frames.");
        }

        if (data.IsEmpty)
        {
            if (_frameCount == 0)
            {
                _leadingDropped++;
                return;
            }

            data = _frames[_frameCount - 1];
        }

        var copies = _frameCount == 0 ? _leadingDropped + 1 : 1;
        _leadingDropped = 0;
        for (var i = 0; i < copies; i++)
        {
            Append(data);
        }
    }

    // The array doubles, so appends cost amortized constant time. A reader that saw the old count indexes either array.
    private void Append(ReadOnlyMemory<byte> data)
    {
        var frames = _frames;
        var count = _frameCount;
        if (count == frames.Length)
        {
            var grown = new ReadOnlyMemory<byte>[count * 2];
            frames.CopyTo(grown, 0);
            frames = grown;
            Volatile.Write(ref _frames, grown);
        }

        frames[count] = data;
        _frameCount = count + 1;
    }
}
