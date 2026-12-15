// SPDX-License-Identifier: Apache-2.0
using System.Buffers.Binary;
using System.Numerics;

namespace Starling.Dom.Media;

// MSE WebM and ISO BMFF byte stream formats §§3–4. Keep the initialization bytes for each
// independently decodable segment. Only the container decoder interprets compressed samples.
internal sealed class SourceBufferContainer
{
    internal const int MaxSegmentBytes = 64 * 1024 * 1024;
    private const uint Ebml = 0x1A45DFA3;
    private const uint Segment = 0x18538067;
    private const uint Info = 0x1549A966;
    private const uint Tracks = 0x1654AE6B;
    private const uint Cluster = 0x1F43B675;
    private readonly bool _webm;
    private readonly Dictionary<uint, uint> _timescales = [];
    private double _secondsPerTick;

    private SourceBufferContainer(string type)
    {
        var essence = type.AsSpan(0, type.IndexOf(';')).Trim();
        _webm = essence.EndsWith("/webm", StringComparison.OrdinalIgnoreCase);
        HasVideo = type.Contains(_webm ? "vp" : "avc1.", StringComparison.Ordinal);
        HasAudio = !HasVideo || type.Contains(_webm ? "opus" : "mp4a.40.2", StringComparison.Ordinal);
    }

    internal static bool Supports(ReadOnlySpan<char> essence) =>
        essence.Equals("video/webm", StringComparison.OrdinalIgnoreCase) || essence.Equals("audio/webm", StringComparison.OrdinalIgnoreCase)
        || essence.Equals("video/mp4", StringComparison.OrdinalIgnoreCase) || essence.Equals("audio/mp4", StringComparison.OrdinalIgnoreCase);

    internal static SourceBufferContainer? Create(string type) =>
        type.Equals(MediaSource.MpegAudioType, StringComparison.OrdinalIgnoreCase) ? null : new(type);

    internal bool HasAudio { get; }
    internal bool HasVideo { get; }
    internal byte[] Initialization { get; private set; } = [];
    internal double Duration { get; private set; } = double.PositiveInfinity;
    internal int Width { get; private set; }
    internal int Height { get; private set; }

    // Zero bytes consumed means that the next append must complete this segment.
    internal int Read(ReadOnlySpan<byte> input, out bool init, out double? timestamp)
    {
        init = false;
        timestamp = null;
        var offset = 0;
        var media = false;
        while (offset < input.Length)
        {
            var start = offset;
            if (!Header(input, ref offset, out var id, out var size))
            {
                return 0;
            }

            if (_webm && id == Segment && init)
            {
                continue;
            }

            if (start == 0)
            {
                init = _webm ? id == Ebml : id == 0x66747970; // ftyp
                media = _webm ? id == Cluster : id == 0x6D6F6F66; // moof
                if (media && Initialization.Length == 0)
                {
                    throw new InvalidDataException();
                }
            }

            if (size > MaxSegmentBytes - offset)
            {
                throw new InvalidDataException();
            }

            if (size > input.Length - offset)
            {
                return 0;
            }

            var payload = input.Slice(offset, (int)size);
            offset += (int)size;
            if (init)
            {
                if ((_webm && id == Tracks) || (!_webm && id == 0x6D6F6F76)) // moov
                {
                    Initialization = input[..offset].ToArray();
                    if (_webm)
                    {
                        InitializeWebm(payload);
                    }
                    else
                    {
                        InitializeMp4(payload);
                    }

                    return offset;
                }

                continue;
            }

            if (media)
            {
                if (_webm)
                {
                    timestamp = Integer(Find(payload, 0xE7)) * _secondsPerTick;
                    return offset;
                }

                if (start == 0)
                {
                    timestamp = FragmentTime(payload);
                    continue;
                }

                if (id != 0x6D646174) // mdat
                {
                    throw new InvalidDataException();
                }

                return offset;
            }

            // SeekHead, Tags, Cues, Void; styp, sidx, free, mfra, emsg, prft.
            if (_webm ? id is 0x114D9B74 or 0x1254C367 or 0x1C53BB6B or 0xEC
                : id is 0x73747970 or 0x73696478 or 0x66726565 or 0x6D667261 or 0x656D7367 or 0x70726674)
            {
                return offset;
            }

            throw new InvalidDataException();
        }

        return 0;
    }

    private void InitializeWebm(ReadOnlySpan<byte> tracks)
    {
        var data = Initialization.AsSpan();
        var offset = 0;
        if (!Header(data, ref offset, out _, out var headerSize) || headerSize > data.Length - offset)
        {
            throw new InvalidDataException();
        }

        offset += (int)headerSize;
        var sizeStart = offset + 4;
        if (!Header(data, ref offset, out var id, out _) || id != Segment)
        {
            throw new InvalidDataException();
        }

        // Each decode receives just one cluster. Mark the enclosing Segment length as unknown
        // without changing the size field width (RFC 8794 §6.2).
        data[sizeStart] = (byte)(0xFF >> (offset - sizeStart - 1));
        data[(sizeStart + 1)..offset].Fill(0xFF);
        var info = Find(data[offset..], Info);
        var scale = Find(info, 0x2AD7B1);
        _secondsPerTick = scale.IsEmpty ? 0.001 : Integer(scale) / 1e9;
        var duration = Find(info, 0x4489);
        var units = duration.Length switch
        {
            4 => BinaryPrimitives.ReadSingleBigEndian(duration),
            8 => BinaryPrimitives.ReadDoubleBigEndian(duration),
            _ => double.PositiveInfinity,
        };
        Duration = units > 0 ? units * _secondsPerTick : double.PositiveInfinity;

        var audio = false;
        var video = false;
        while (!tracks.IsEmpty)
        {
            var track = Next(ref tracks, out var kind);
            if (kind != 0xAE)
            {
                continue;
            }

            var codec = Find(track, 0x86);
            if (codec.SequenceEqual("V_VP9"u8) && !video)
            {
                video = true;
                var dimensions = Find(track, 0xE0);
                Width = Dimension(Find(dimensions, 0xB0));
                Height = Dimension(Find(dimensions, 0xBA));
            }
            else if (codec.SequenceEqual("A_OPUS"u8) && !audio)
            {
                audio = true;
            }
            else
            {
                throw new InvalidDataException();
            }
        }

        if (audio != HasAudio || video != HasVideo || _secondsPerTick <= 0)
        {
            throw new InvalidDataException();
        }

        static int Dimension(ReadOnlySpan<byte> value) => Integer(value) is > 0 and <= 16384 and var size
            ? (int)size : throw new InvalidDataException();
    }

    private void InitializeMp4(ReadOnlySpan<byte> movie)
    {
        if (Find(movie, 0x6D766578).IsEmpty) // mvex
        {
            throw new InvalidDataException();
        }

        _timescales.Clear();
        var audio = false;
        var video = false;
        while (!movie.IsEmpty)
        {
            var track = Next(ref movie, out var kind);
            if (kind != 0x7472616B) // trak
            {
                continue;
            }

            var header = Find(track, 0x746B6864); // tkhd
            var media = Find(track, 0x6D646961); // mdia
            var clock = Find(media, 0x6D646864); // mdhd
            var scale = Field(clock);
            if (scale == 0 || !_timescales.TryAdd(Field(header), scale))
            {
                throw new InvalidDataException();
            }

            var table = Find(Find(media, 0x6D696E66), 0x7374626C); // minf/stbl
            var descriptions = Find(table, 0x73747364); // stsd
            if (descriptions.Length < 16)
            {
                throw new InvalidDataException();
            }

            var codec = descriptions.Slice(12, 4);
            if (codec.SequenceEqual("avc1"u8) && !video)
            {
                video = true;
                Width = BinaryPrimitives.ReadUInt16BigEndian(header[^8..]);
                Height = BinaryPrimitives.ReadUInt16BigEndian(header[^4..]);
            }
            else if (codec.SequenceEqual("mp4a"u8) && !audio)
            {
                audio = true;
            }
            else
            {
                throw new InvalidDataException();
            }
        }

        if (audio != HasAudio || video != HasVideo)
        {
            throw new InvalidDataException();
        }

        static uint Field(ReadOnlySpan<byte> box)
        {
            var index = !box.IsEmpty && box[0] == 1 ? 20 : 12;
            return box.Length >= index + 4 ? BinaryPrimitives.ReadUInt32BigEndian(box[index..]) : throw new InvalidDataException();
        }
    }

    private double FragmentTime(ReadOnlySpan<byte> fragment)
    {
        var start = double.PositiveInfinity;
        while (!fragment.IsEmpty)
        {
            var track = Next(ref fragment, out var kind);
            if (kind != 0x74726166) // traf
            {
                continue;
            }

            var header = Find(track, 0x74666864); // tfhd
            var time = Find(track, 0x74666474); // tfdt
            if (header.Length < 8 || time.Length < 8 || !_timescales.TryGetValue(BinaryPrimitives.ReadUInt32BigEndian(header[4..]), out var scale))
            {
                throw new InvalidDataException();
            }

            start = Math.Min(start, Integer(time[4..]) / (double)scale);
        }

        return double.IsFinite(start) ? start : throw new InvalidDataException();
    }

    private ReadOnlySpan<byte> Find(ReadOnlySpan<byte> data, uint wanted)
    {
        while (!data.IsEmpty)
        {
            var payload = Next(ref data, out var id);
            if (id == wanted)
            {
                return payload;
            }
        }

        return [];
    }

    private ReadOnlySpan<byte> Next(scoped ref ReadOnlySpan<byte> data, out uint id)
    {
        var offset = 0;
        if (!Header(data, ref offset, out id, out var size) || size > data.Length - offset)
        {
            throw new InvalidDataException();
        }

        var payload = data.Slice(offset, (int)size);
        data = data[(offset + (int)size)..];
        return payload;
    }

    private bool Header(ReadOnlySpan<byte> data, ref int offset, out uint id, out long size)
    {
        id = 0;
        size = 0;
        var rest = data[offset..];
        if (!_webm)
        {
            if (rest.Length < 8)
            {
                return false;
            }

            var length = BinaryPrimitives.ReadUInt32BigEndian(rest);
            id = BinaryPrimitives.ReadUInt32BigEndian(rest[4..]);
            var header = length == 1 ? 16 : 8;
            if (rest.Length < header)
            {
                return false;
            }

            var total = length == 1 ? BinaryPrimitives.ReadInt64BigEndian(rest[8..]) : length;
            size = total >= header ? total - header : throw new InvalidDataException();
            offset += header;
            return true;
        }

        var name = BitOperations.LeadingZeroCount((uint)rest[0]) - 23;
        if (name > 4)
        {
            throw new InvalidDataException();
        }

        if (rest.Length <= name)
        {
            return false;
        }

        id = (uint)Integer(rest[..name]);
        var width = BitOperations.LeadingZeroCount((uint)rest[name]) - 23;
        if (width > 8)
        {
            throw new InvalidDataException();
        }

        if (rest.Length < name + width)
        {
            return false;
        }

        size = (long)Integer(rest.Slice(name, width)) & ((1L << (7 * width)) - 1);
        offset += name + width;
        return true;
    }

    private static ulong Integer(ReadOnlySpan<byte> data)
    {
        if (data.Length is 0 or > 8)
        {
            throw new InvalidDataException();
        }

        ulong result = 0;
        foreach (var value in data)
        {
            result = (result << 8) | value;
        }

        return result;
    }
}
