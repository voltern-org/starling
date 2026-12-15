// SPDX-License-Identifier: Apache-2.0
using System.Buffers.Binary;
using System.Text;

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
}

/// <summary>
/// Reads Motion JPEG video from AVI files (the Microsoft RIFF AVI format, with OpenDML <c>AVIX</c> extensions).
/// Only the first video stream is read, and it must use the <c>MJPG</c> compression.
/// </summary>
public static class AviDemuxer
{
    // Frames per resource. An hour at 60 fps fits.
    private const int MaxFrames = 216_000;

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

        Header? header = null;
        var frames = new List<ReadOnlyMemory<byte>>();
        var offset = 0;

        // The first RIFF holds the headers. OpenDML files continue the movie in RIFF 'AVIX' lists after it.
        while (offset <= bytes.Length - 12 && bytes.Slice(offset, 4).SequenceEqual("RIFF"u8))
        {
            var form = bytes.Slice(offset + 8, 4);
            var end = ChunkEnd(bytes, offset);
            if (offset == 0 || form.SequenceEqual("AVIX"u8))
            {
                ReadList(file, offset + 12, end, ref header, frames);
            }

            offset = Pad(end);
        }

        if (header is not { } video)
        {
            throw new MediaDecodeException("The AVI file has no Motion JPEG video stream.");
        }

        return new MotionJpegTrack(video.Width, video.Height, video.FrameDuration, FillDroppedFrames(frames));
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

    private static void ReadList(ReadOnlyMemory<byte> file, int start, int end, ref Header? header, List<ReadOnlyMemory<byte>> frames)
    {
        var bytes = file.Span;
        var offset = start;
        while (offset <= end - 8)
        {
            var id = bytes.Slice(offset, 4);
            var chunkEnd = ChunkEnd(bytes, offset);
            if (id.SequenceEqual("LIST"u8) && offset <= end - 12)
            {
                var type = bytes.Slice(offset + 8, 4);
                if (type.SequenceEqual("hdrl"u8) && header is null)
                {
                    header = ReadHeaderList(bytes[(offset + 12)..Math.Min(chunkEnd, end)]);
                }
                else if ((type.SequenceEqual("movi"u8) || type.SequenceEqual("rec "u8)) && header is { } video)
                {
                    ReadMovie(file, offset + 12, Math.Min(chunkEnd, end), video.FrameChunk, frames);
                }
            }

            offset = Pad(chunkEnd);
        }
    }

    private static void ReadMovie(ReadOnlyMemory<byte> file, int start, int end, uint frameChunk, List<ReadOnlyMemory<byte>> frames)
    {
        var bytes = file.Span;
        var offset = start;
        while (offset <= end - 8)
        {
            var size = BinaryPrimitives.ReadUInt32LittleEndian(bytes[(offset + 4)..]);
            if (size > (uint)(end - offset - 8))
            {
                // A truncated last chunk ends the movie.
                return;
            }

            var id = BinaryPrimitives.ReadUInt32LittleEndian(bytes[offset..]);
            if (id == LittleEndian("LIST"u8) && size >= 4)
            {
                ReadMovie(file, offset + 12, offset + 8 + (int)size, frameChunk, frames);
            }
            else if ((id & 0xFFFF) == (frameChunk & 0xFFFF) && (id >> 16) is 0x6364 or 0x6264)
            {
                if (frames.Count == MaxFrames)
                {
                    throw new MediaDecodeException("The AVI file has too many frames.");
                }

                frames.Add(file.Slice(offset + 8, (int)size));
            }

            offset = Pad(offset + 8 + (int)size);
        }
    }

    private static Header? ReadHeaderList(ReadOnlySpan<byte> list)
    {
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
                if (ReadStream(list[(offset + 12)..end], streamIndex, microsecondsPerFrame) is { } header)
                {
                    return header;
                }

                streamIndex++;
            }

            offset = Pad(end);
        }

        return null;
    }

    private static Header? ReadStream(ReadOnlySpan<byte> list, int streamIndex, double microsecondsPerFrame)
    {
        ReadOnlySpan<byte> streamHeader = default;
        ReadOnlySpan<byte> format = default;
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
                format = list[(offset + 8)..end];
            }

            offset = Pad(end);
        }

        if (streamHeader.Length < 36 || !streamHeader[..4].SequenceEqual("vids"u8))
        {
            return null;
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

        var digits = (uint)('0' + (streamIndex / 10 % 10)) | ((uint)('0' + (streamIndex % 10)) << 8);
        return new Header(width, height, frameDuration, digits);
    }

    private static bool IsMotionJpeg(ReadOnlySpan<byte> compression)
        => Ascii.EqualsIgnoreCase(compression, "MJPG"u8);

    // A dropped frame is an empty chunk: it repeats the frame before it, or the first frame at the start.
    private static ReadOnlyMemory<byte>[] FillDroppedFrames(List<ReadOnlyMemory<byte>> frames)
    {
        var filled = frames.ToArray();
        var first = Array.FindIndex(filled, static frame => !frame.IsEmpty);
        if (first < 0)
        {
            throw new MediaDecodeException("The AVI video stream has no frame.");
        }

        for (var i = 0; i < filled.Length; i++)
        {
            if (filled[i].IsEmpty)
            {
                filled[i] = i < first ? filled[first] : filled[i - 1];
            }
        }

        return filled;
    }

    // The end of a chunk's data, clamped to the buffer.
    private static int ChunkEnd(ReadOnlySpan<byte> bytes, int offset)
    {
        var size = BinaryPrimitives.ReadUInt32LittleEndian(bytes[(offset + 4)..]);
        return (int)Math.Min(offset + 8L + size, bytes.Length);
    }

    // RIFF chunks start on even offsets.
    private static int Pad(int offset) => offset + (offset & 1);

    private static uint LittleEndian(ReadOnlySpan<byte> fourCc) => BinaryPrimitives.ReadUInt32LittleEndian(fourCc);

    private readonly record struct Header(int Width, int Height, double FrameDuration, uint FrameChunk);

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
