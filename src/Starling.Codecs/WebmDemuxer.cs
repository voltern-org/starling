// SPDX-License-Identifier: Apache-2.0
using System.Buffers.Binary;
using System.Numerics;
using System.Text;
using Starling.Common.Media;

namespace Starling.Codecs;

/// <summary>One compressed frame of a WebM track.</summary>
/// <param name="Data">The frame data. The memory slices the demuxed file.</param>
/// <param name="Start">The frame's timestamp in seconds, not below zero.</param>
public readonly record struct WebmFrame(ReadOnlyMemory<byte> Data, double Start);

/// <summary>The first video track of a WebM file, with its frames in decode order.</summary>
public sealed class WebmVideoTrack
{
    internal WebmVideoTrack(string codecId, int width, int height, IReadOnlyList<WebmFrame> frames, double duration)
    {
        CodecId = codecId;
        Width = width;
        Height = height;
        Frames = frames;
        Duration = duration;
    }

    /// <summary>The Matroska codec ID, such as <c>V_VP8</c>.</summary>
    public string CodecId { get; }

    /// <summary>The frame width in pixels from the track header.</summary>
    public int Width { get; }

    /// <summary>The frame height in pixels from the track header.</summary>
    public int Height { get; }

    /// <summary>The frames in file order, which is decode order. Their timestamps do not decrease.</summary>
    public IReadOnlyList<WebmFrame> Frames { get; }

    /// <summary>The length in seconds: the segment duration when the file gives one, else the end of the last
    /// frame.</summary>
    public double Duration { get; }
}

/// <summary>The first audio track of a WebM file, with its frames in decode order.</summary>
public sealed class WebmAudioTrack
{
    internal WebmAudioTrack(string codecId, int channels, double sampleRate, ReadOnlyMemory<byte> codecPrivate, IReadOnlyList<WebmFrame> frames)
    {
        CodecId = codecId;
        Channels = channels;
        SampleRate = sampleRate;
        CodecPrivate = codecPrivate;
        Frames = frames;
    }

    /// <summary>The Matroska codec ID.</summary>
    public string CodecId { get; }

    /// <summary>The channel count from the track header.</summary>
    public int Channels { get; }

    /// <summary>The sampling frequency in hertz from the track header.</summary>
    public double SampleRate { get; }

    /// <summary>The track's <c>CodecPrivate</c> data, or empty without one. The memory slices the demuxed
    /// file.</summary>
    public ReadOnlyMemory<byte> CodecPrivate { get; }

    /// <summary>The frames in file order, with laced blocks split into their frames. A laced frame after the first
    /// has the block's timestamp.</summary>
    public IReadOnlyList<WebmFrame> Frames { get; }
}

/// <summary>The first video track and the first audio track of a WebM file. At least one is present.</summary>
/// <param name="Video">The first video track that has a frame, or null.</param>
/// <param name="Audio">The first audio track that has a frame, or null.</param>
public sealed record WebmTracks(WebmVideoTrack? Video, WebmAudioTrack? Audio);

/// <summary>
/// Reads the first video track and the first audio track of a WebM file (the Matroska subset that the WebM container
/// guidelines define). Audio blocks may use Xiph, EBML or fixed-size lacing (RFC 9559 section 10.3). Laced video
/// blocks, content encodings and decreasing video timestamps are rejected. A truncated file keeps its complete
/// blocks, and clusters of unknown size end at the next top-level element.
/// </summary>
public static class WebmDemuxer
{
    private const uint EbmlId = 0x1A45DFA3;
    private const uint DocTypeId = 0x4282;
    private const uint SegmentId = 0x18538067;
    private const uint InfoId = 0x1549A966;
    private const uint TimestampScaleId = 0x2AD7B1;
    private const uint DurationId = 0x4489;
    private const uint TracksId = 0x1654AE6B;
    private const uint TrackEntryId = 0xAE;
    private const uint TrackNumberId = 0xD7;
    private const uint TrackTypeId = 0x83;
    private const uint CodecIdId = 0x86;
    private const uint DefaultDurationId = 0x23E383;
    private const uint VideoId = 0xE0;
    private const uint AudioId = 0xE1;
    private const uint SamplingFrequencyId = 0xB5;
    private const uint ChannelsId = 0x9F;
    private const uint CodecPrivateId = 0x63A2;
    private const uint PixelWidthId = 0xB0;
    private const uint PixelHeightId = 0xBA;
    private const uint ContentEncodingsId = 0x6D80;
    private const uint ClusterId = 0x1F43B675;
    private const uint ClusterTimestampId = 0xE7;
    private const uint SimpleBlockId = 0xA3;
    private const uint BlockGroupId = 0xA0;
    private const uint BlockId = 0xA1;

    // Top-level elements that end a cluster of unknown size.
    private static ReadOnlySpan<uint> TopLevelIds =>
    [
        ClusterId, InfoId, TracksId, 0x114D9B74, 0x1C53BB6B, 0x1254C367, 0x1043A770, 0x1941A469,
    ];

    private const int MaxFrames = 216_000;

    private const int MaxAudioFrames = 1_500_000;

    // Track types of RFC 9559 section 5.1.4.1.3.
    private const ulong VideoTrack = 1;
    private const ulong AudioTrack = 2;
    private const int MaxSide = 16_384;
    private const ulong UnknownSize = ulong.MaxValue;

    /// <summary>Whether <paramref name="bytes"/> starts with an EBML header.</summary>
    public static bool IsWebm(ReadOnlySpan<byte> bytes) => bytes is [0x1A, 0x45, 0xDF, 0xA3, ..];

    /// <summary>Reads the first video track and the first audio track.</summary>
    /// <exception cref="MediaDecodeException">The file is not WebM or Matroska, has no video or audio track with a
    /// frame, or a track it reads uses a feature this reader rejects.</exception>
    public static WebmTracks Demux(ReadOnlyMemory<byte> file)
    {
        var segment = ReadSegment(file, readVideoFrames: true);
        WebmVideoTrack? video = null;
        if (segment.Video is { } videoHeader && segment.VideoFrames.Count > 0)
        {
            var last = segment.VideoFrames[^1].Start;
            var duration = segment.Duration is { } given && given >= last
                ? given
                : last + (videoHeader.DefaultDuration / 1e9);
            video = new WebmVideoTrack(videoHeader.CodecId, videoHeader.Width, videoHeader.Height, segment.VideoFrames, duration);
        }

        WebmAudioTrack? audio = null;
        if (segment.Audio is { } audioHeader && segment.AudioFrames.Count > 0)
        {
            audio = new WebmAudioTrack(audioHeader.CodecId, audioHeader.Channels, audioHeader.SampleRate, audioHeader.CodecPrivate, segment.AudioFrames);
        }

        if (video is null && audio is null)
        {
            throw new MediaDecodeException("The WebM file has no video or audio track with a frame.");
        }

        return new WebmTracks(video, audio);
    }

    /// <summary>
    /// Reads the first audio track's header, the Segment Information duration and the audio frames, as a Media Source
    /// Extensions WebM byte stream needs them: an initialization segment alone gives the header and no frames, and the
    /// initialization segment followed by a cluster gives that cluster's frames. Video frames are not read.
    /// </summary>
    /// <exception cref="MediaDecodeException">The bytes are not WebM or Matroska, or a track uses a feature this
    /// reader rejects.</exception>
    public static WebmAudioContent DemuxAudio(ReadOnlyMemory<byte> file)
    {
        var segment = ReadSegment(file, readVideoFrames: false);
        var audio = segment.Audio is { } header
            ? new WebmAudioTrackHeader(header.CodecId, header.Channels, header.SampleRate, header.CodecPrivate)
            : null;
        var packets = new WebmAudioPacket[segment.AudioFrames.Count];
        for (var i = 0; i < packets.Length; i++)
        {
            packets[i] = new WebmAudioPacket(segment.AudioFrames[i].Start, segment.AudioFrames[i].Data);
        }

        return new WebmAudioContent(audio, segment.Video is not null, packets, segment.Duration);
    }

    private static SegmentState ReadSegment(ReadOnlyMemory<byte> file, bool readVideoFrames)
    {
        var bytes = file.Span;
        var position = 0;
        if (!IsWebm(bytes) || !TryReadHeader(bytes, ref position, out var id, out var size) || id != EbmlId)
        {
            throw new MediaDecodeException("Not a WebM file.");
        }

        var headerEnd = End(bytes, position, size);
        var docType = FindString(bytes, position, headerEnd, DocTypeId) ?? "matroska";
        if (docType is not ("webm" or "matroska"))
        {
            throw new MediaDecodeException("Not a WebM file.");
        }

        position = headerEnd;
        while (TryReadHeader(bytes, ref position, out id, out size))
        {
            var end = End(bytes, position, size);
            if (id == SegmentId)
            {
                return ReadSegment(file, position, end, readVideoFrames);
            }

            position = end;
        }

        throw new MediaDecodeException("The WebM file has no segment.");
    }

    private static SegmentState ReadSegment(ReadOnlyMemory<byte> file, int position, int end, bool readVideoFrames)
    {
        var bytes = file.Span;
        var segment = new SegmentState { ReadVideoFrames = readVideoFrames };
        while (position < end && TryReadHeader(bytes, ref position, out var id, out var size))
        {
            if (id == ClusterId)
            {
                position = ReadCluster(file, position, size == UnknownSize ? end : End(bytes, position, size), segment);
                continue;
            }

            var elementEnd = End(bytes, position, size);
            if (id == InfoId)
            {
                ReadInfo(bytes, position, elementEnd, segment);
            }
            else if (id == TracksId && segment.Video is null && segment.Audio is null)
            {
                ReadTracks(file, position, elementEnd, segment);
            }

            position = elementEnd;
        }

        return segment;
    }

    private static void ReadInfo(ReadOnlySpan<byte> bytes, int position, int end, SegmentState segment)
    {
        double? duration = null;
        while (position < end && TryReadHeader(bytes, ref position, out var id, out var size))
        {
            var elementEnd = End(bytes, position, size);
            if (id == TimestampScaleId)
            {
                var scale = ReadUnsigned(bytes[position..elementEnd]);
                if (scale is 0 or > 1_000_000_000)
                {
                    throw new MediaDecodeException("The WebM timestamp scale is invalid.");
                }

                segment.TimestampScale = scale;
            }
            else if (id == DurationId)
            {
                duration = ReadFloat(bytes[position..elementEnd]);
            }

            position = elementEnd;
        }

        // The duration counts in timestamp units, so it applies with the scale that the same Info gives.
        if (duration is { } units && double.IsFinite(units) && units >= 0)
        {
            segment.Duration = units * segment.TimestampScale / 1e9;
        }
    }

    private static void ReadTracks(ReadOnlyMemory<byte> file, int position, int end, SegmentState segment)
    {
        var bytes = file.Span;
        while (position < end && TryReadHeader(bytes, ref position, out var id, out var size))
        {
            var elementEnd = End(bytes, position, size);
            if (id == TrackEntryId)
            {
                ReadTrackEntry(file, position, elementEnd, segment);
            }

            position = elementEnd;
        }
    }

    // Keeps the entry when it is the first video or the first audio track.
    private static void ReadTrackEntry(ReadOnlyMemory<byte> file, int position, int end, SegmentState segment)
    {
        var bytes = file.Span;
        ulong number = 0;
        ulong type = 0;
        ulong defaultDuration = 0;
        var codecId = "";
        var codecPrivate = ReadOnlyMemory<byte>.Empty;
        var width = 0UL;
        var height = 0UL;
        var channels = 1UL;
        var sampleRate = 8000.0;
        var encoded = false;
        while (position < end && TryReadHeader(bytes, ref position, out var id, out var size))
        {
            var elementEnd = End(bytes, position, size);
            var data = bytes[position..elementEnd];
            switch (id)
            {
                case TrackNumberId:
                    number = ReadUnsigned(data);
                    break;
                case TrackTypeId:
                    type = ReadUnsigned(data);
                    break;
                case CodecIdId:
                    codecId = Encoding.ASCII.GetString(data).TrimEnd('\0');
                    break;
                case CodecPrivateId:
                    codecPrivate = file[position..elementEnd];
                    break;
                case DefaultDurationId:
                    defaultDuration = ReadUnsigned(data);
                    break;
                case ContentEncodingsId:
                    encoded = true;
                    break;
                case VideoId:
                    width = FindUnsigned(bytes, position, elementEnd, PixelWidthId) ?? 0;
                    height = FindUnsigned(bytes, position, elementEnd, PixelHeightId) ?? 0;
                    break;
                case AudioId:
                    channels = FindUnsigned(bytes, position, elementEnd, ChannelsId) ?? 1;
                    sampleRate = FindFloat(bytes, position, elementEnd, SamplingFrequencyId) ?? 8000.0;
                    break;
            }

            position = elementEnd;
        }

        if ((type == VideoTrack && segment.Video is not null) || (type == AudioTrack && segment.Audio is not null)
            || type is not (VideoTrack or AudioTrack))
        {
            return;
        }

        if (encoded)
        {
            throw new MediaDecodeException("The WebM track is compressed or encrypted.");
        }

        if (number == 0 || number == segment.Video?.Number || number == segment.Audio?.Number)
        {
            throw new MediaDecodeException("The WebM track number is invalid.");
        }

        if (type == VideoTrack)
        {
            if (width is 0 or > MaxSide || height is 0 or > MaxSide)
            {
                throw new MediaDecodeException("The WebM video track header is invalid.");
            }

            segment.Video = new VideoHeader(number, codecId, (int)width, (int)height, defaultDuration);
            return;
        }

        if (channels is 0 or > 255 || !double.IsFinite(sampleRate) || sampleRate is < 1 or > 1_000_000)
        {
            throw new MediaDecodeException("The WebM audio track header is invalid.");
        }

        segment.Audio = new AudioHeader(number, codecId, (int)channels, sampleRate, codecPrivate);
    }

    // Returns the position after the cluster.
    private static int ReadCluster(ReadOnlyMemory<byte> file, int position, int end, SegmentState segment)
    {
        var bytes = file.Span;
        ulong clusterTimestamp = 0;
        while (position < end)
        {
            var start = position;
            if (!TryReadHeader(bytes, ref position, out var id, out var size))
            {
                return end;
            }

            if (TopLevelIds.Contains(id))
            {
                return start;
            }

            var elementEnd = End(bytes, position, size);
            if (id == ClusterTimestampId)
            {
                clusterTimestamp = ReadUnsigned(bytes[position..elementEnd]);
            }
            else if (id == SimpleBlockId && size != UnknownSize && elementEnd - position == (long)size)
            {
                ReadBlock(file.Slice(position, elementEnd - position), clusterTimestamp, segment);
            }
            else if (id == BlockGroupId)
            {
                var child = position;
                while (child < elementEnd && TryReadHeader(bytes, ref child, out var childId, out var childSize))
                {
                    var childEnd = End(bytes, child, childSize);
                    if (childId == BlockId && childSize != UnknownSize && childEnd - child == (long)childSize)
                    {
                        ReadBlock(file.Slice(child, childEnd - child), clusterTimestamp, segment);
                    }

                    child = childEnd;
                }
            }

            position = elementEnd;
        }

        return end;
    }

    private static void ReadBlock(ReadOnlyMemory<byte> block, ulong clusterTimestamp, SegmentState segment)
    {
        var bytes = block.Span;
        var position = 0;
        if (!TryReadVint(bytes, ref position, out var number, keepUnknown: false) || position + 3 > bytes.Length)
        {
            return;
        }

        var relative = BinaryPrimitives.ReadInt16BigEndian(bytes[position..]);
        var flags = bytes[position + 2];
        var units = Math.Max((double)clusterTimestamp + relative, 0);
        var start = units * segment.TimestampScale / 1e9;
        var data = block[(position + 3)..];
        if (number == segment.Video?.Number)
        {
            if (!segment.ReadVideoFrames)
            {
                return;
            }

            if ((flags & 0x06) != 0)
            {
                throw new MediaDecodeException("Laced WebM video blocks are not supported.");
            }

            if (segment.VideoFrames.Count == MaxFrames)
            {
                throw new MediaDecodeException("The WebM video track has too many frames.");
            }

            if (segment.VideoFrames.Count > 0 && start < segment.VideoFrames[^1].Start)
            {
                throw new MediaDecodeException("The WebM video timestamps decrease.");
            }

            segment.VideoFrames.Add(new WebmFrame(data, start));
        }
        else if (number == segment.Audio?.Number)
        {
            Unlace(data, (flags >> 1) & 3, start, segment);
        }
    }

    // RFC 9559 section 10.3: lacing 0 is none, 1 Xiph, 2 fixed-size and 3 EBML. A block whose lace sizes do not fit
    // its data is dropped.
    private static void Unlace(ReadOnlyMemory<byte> data, int lacing, double start, SegmentState segment)
    {
        if (lacing == 0)
        {
            Add(segment, data, start);
            return;
        }

        var bytes = data.Span;
        if (bytes.IsEmpty)
        {
            return;
        }

        var count = bytes[0] + 1;
        var position = 1;
        Span<long> sizes = stackalloc long[256];
        long total = 0;
        for (var i = 0; i < count - 1; i++)
        {
            long size;
            if (lacing == 1)
            {
                size = 0;
                int value;
                do
                {
                    if (position >= bytes.Length)
                    {
                        return;
                    }

                    value = bytes[position++];
                    size += value;
                }
                while (value == 255);
            }
            else if (lacing == 3)
            {
                var vintStart = position;
                if (!TryReadVint(bytes, ref position, out var raw, keepUnknown: false))
                {
                    return;
                }

                // Sizes after the first are differences, stored with a bias of half the vint range.
                var length = position - vintStart;
                size = i == 0 ? (long)raw : sizes[i - 1] + ((long)raw - ((1L << ((7 * length) - 1)) - 1));
            }
            else
            {
                size = (bytes.Length - 1) / count;
            }

            if (size < 0)
            {
                return;
            }

            sizes[i] = size;
            total += size;
        }

        if (lacing == 2 && (bytes.Length - 1) % count != 0)
        {
            return;
        }

        var last = bytes.Length - position - total;
        if (last < 0)
        {
            return;
        }

        sizes[count - 1] = last;
        for (var i = 0; i < count; i++)
        {
            Add(segment, data.Slice(position, (int)sizes[i]), start);
            position += (int)sizes[i];
        }

        // The limit counts every frame of the file, also when a cluster reader drains the list between clusters.
        static void Add(SegmentState segment, ReadOnlyMemory<byte> frame, double start)
        {
            if (segment.AudioFrameTotal == MaxAudioFrames)
            {
                throw new MediaDecodeException("The WebM audio track has too many frames.");
            }

            segment.AudioFrameTotal++;
            segment.AudioFrames.Add(new WebmFrame(frame, start));
        }
    }

    // Reads an element ID and size. False at the end of the data or on an invalid header.
    private static bool TryReadHeader(ReadOnlySpan<byte> bytes, ref int position, out uint id, out ulong size)
    {
        id = 0;
        size = 0;
        if (position >= bytes.Length)
        {
            return false;
        }

        var length = BitOperations.LeadingZeroCount((uint)bytes[position]) - 23;
        if (length > 4 || position + length > bytes.Length)
        {
            return false;
        }

        for (var i = 0; i < length; i++)
        {
            id = (id << 8) | bytes[position + i];
        }

        position += length;
        if (!TryReadVint(bytes, ref position, out size, keepUnknown: true))
        {
            return false;
        }

        return true;
    }

    // An EBML variable-length integer with its length marker removed. With keepUnknown, a value of all one bits
    // reads as UnknownSize.
    private static bool TryReadVint(ReadOnlySpan<byte> bytes, ref int position, out ulong value, bool keepUnknown)
    {
        value = 0;
        if (position >= bytes.Length || bytes[position] == 0)
        {
            return false;
        }

        var length = BitOperations.LeadingZeroCount((uint)bytes[position]) - 23;
        if (position + length > bytes.Length)
        {
            return false;
        }

        value = bytes[position] & (0xFFu >> length);
        var allOnes = value == 0xFFu >> length;
        for (var i = 1; i < length; i++)
        {
            value = (value << 8) | bytes[position + i];
            allOnes &= bytes[position + i] == 0xFF;
        }

        position += length;
        if (keepUnknown && allOnes)
        {
            value = UnknownSize;
        }

        return true;
    }

    // The end of an element's data, clamped to the file so a truncated element reads what is present.
    private static int End(ReadOnlySpan<byte> bytes, int position, ulong size)
        => size >= (ulong)(bytes.Length - position) ? bytes.Length : position + (int)size;

    private static ulong ReadUnsigned(ReadOnlySpan<byte> data)
    {
        if (data.Length > 8)
        {
            throw new MediaDecodeException("A WebM integer is too long.");
        }

        ulong value = 0;
        foreach (var b in data)
        {
            value = (value << 8) | b;
        }

        return value;
    }

    private static double ReadFloat(ReadOnlySpan<byte> data) => data.Length switch
    {
        4 => BinaryPrimitives.ReadSingleBigEndian(data),
        8 => BinaryPrimitives.ReadDoubleBigEndian(data),
        _ => double.NaN,
    };

    private static ulong? FindUnsigned(ReadOnlySpan<byte> bytes, int position, int end, uint wanted)
    {
        while (position < end && TryReadHeader(bytes, ref position, out var id, out var size))
        {
            var elementEnd = End(bytes, position, size);
            if (id == wanted)
            {
                return ReadUnsigned(bytes[position..elementEnd]);
            }

            position = elementEnd;
        }

        return null;
    }

    private static double? FindFloat(ReadOnlySpan<byte> bytes, int position, int end, uint wanted)
    {
        while (position < end && TryReadHeader(bytes, ref position, out var id, out var size))
        {
            var elementEnd = End(bytes, position, size);
            if (id == wanted)
            {
                return ReadFloat(bytes[position..elementEnd]);
            }

            position = elementEnd;
        }

        return null;
    }

    private static string? FindString(ReadOnlySpan<byte> bytes, int position, int end, uint wanted)
    {
        while (position < end && TryReadHeader(bytes, ref position, out var id, out var size))
        {
            var elementEnd = End(bytes, position, size);
            if (id == wanted)
            {
                return Encoding.ASCII.GetString(bytes[position..elementEnd]).TrimEnd('\0');
            }

            position = elementEnd;
        }

        return null;
    }

    private sealed record VideoHeader(ulong Number, string CodecId, int Width, int Height, ulong DefaultDuration);

    private sealed record AudioHeader(ulong Number, string CodecId, int Channels, double SampleRate, ReadOnlyMemory<byte> CodecPrivate);

    private sealed class SegmentState
    {
        public bool ReadVideoFrames { get; init; }

        public ulong TimestampScale { get; set; } = 1_000_000;

        public double? Duration { get; set; }

        public VideoHeader? Video { get; set; }

        public AudioHeader? Audio { get; set; }

        public List<WebmFrame> VideoFrames { get; } = [];

        public List<WebmFrame> AudioFrames { get; } = [];

        public int AudioFrameTotal { get; set; }
    }

    /// <summary>
    /// Reads the audio of a WebM file one cluster at a time, for input that arrives progressively. The reader keeps
    /// the timestamp scale, the track numbers and the per-file frame limit of the initialization data, so each cluster
    /// is read alone.
    /// </summary>
    public sealed class AudioClusterReader
    {
        private readonly SegmentState _segment;

        /// <summary>Reads the EBML header, <c>Info</c> and <c>Tracks</c>. The reader keeps no reference to
        /// <paramref name="init"/>.</summary>
        /// <param name="init">The file from its start through the end of <c>Tracks</c>, without a cluster.</param>
        /// <exception cref="MediaDecodeException">The bytes are not WebM or Matroska, or a track uses a feature this
        /// reader rejects.</exception>
        public AudioClusterReader(ReadOnlyMemory<byte> init)
        {
            _segment = ReadSegment(init, readVideoFrames: false);
            if (_segment.Audio is { } header)
            {
                var codecPrivate = header.CodecPrivate.ToArray();
                _segment.Audio = header with { CodecPrivate = codecPrivate };
                Audio = new WebmAudioTrackHeader(header.CodecId, header.Channels, header.SampleRate, codecPrivate);
            }

            HasVideo = _segment.Video is not null;
        }

        /// <summary>The first audio track, or null when <c>Tracks</c> lists none.</summary>
        public WebmAudioTrackHeader? Audio { get; }

        /// <summary>True when <c>Tracks</c> lists a video track.</summary>
        public bool HasVideo { get; }

        /// <summary>Reads the audio frames of one cluster in file order. The frames refer to
        /// <paramref name="cluster"/>, which must stay unchanged while they are used.</summary>
        /// <param name="cluster">One Cluster element from its header. A cluster of unknown size ends at the end of
        /// the bytes or at the next top-level element.</param>
        /// <exception cref="MediaDecodeException">The bytes do not start with a cluster, or the file's audio exceeds
        /// the frame limit.</exception>
        public IReadOnlyList<WebmAudioPacket> ReadCluster(ReadOnlyMemory<byte> cluster)
        {
            var bytes = cluster.Span;
            var position = 0;
            if (!TryReadHeader(bytes, ref position, out var id, out var size) || id != ClusterId)
            {
                throw new MediaDecodeException("The bytes do not start with a WebM cluster.");
            }

            _segment.AudioFrames.Clear();
            WebmDemuxer.ReadCluster(cluster, position, size == UnknownSize ? bytes.Length : End(bytes, position, size), _segment);
            var packets = new WebmAudioPacket[_segment.AudioFrames.Count];
            for (var i = 0; i < packets.Length; i++)
            {
                packets[i] = new WebmAudioPacket(_segment.AudioFrames[i].Start, _segment.AudioFrames[i].Data);
            }

            _segment.AudioFrames.Clear();
            return packets;
        }
    }
}
