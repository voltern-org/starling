// SPDX-License-Identifier: Apache-2.0
using System.Runtime.InteropServices;
using Mediana;
using Mediana.Codecs.Aac;
using Mediana.Codecs.H264;
using Mediana.Codecs.Opus;
using Mediana.Codecs.Vp9;
using Mediana.Containers.Matroska;
using Mediana.Containers.Mp4;
using Mediana.Core.Timing;
using Mediana.Core.Video;
using Mediana.Execution;
using Mediana.IO;
using Mediana.Processing;
using Starling.Common.Image;
using Starling.Common.Media;

namespace Starling.Codecs;

public sealed record ContainerMedia(DecodedAudio? Audio, DecodedVideo? Video);

public static class ContainerMediaDecoder
{
    private const int ByteLimit = 256 * 1024 * 1024;
    private static readonly MediaEngine Engine = new MediaEngineBuilder()
        .AddContainer(new MatroskaReaderFactory(new MatroskaReadOptions
        {
            MaxMetadataBytes = 16 << 20,
            MaxIndexBytes = 64 << 20,
            MaxTracks = 128,
            MaxBlocks = 1_000_000,
            MaxFrameBytes = 64 << 20,
            MaxElements = 2_000_000,
            MaxPacketsPerTrack = 1_000_000,
        }))
        .AddContainer(new Mp4ReaderFactory(new Mp4ReadOptions
        {
            TimestampMode = Mp4TimestampMode.LinearMovie,
            MaxMetadataBytes = 32 << 20,
            MaxTracks = 128,
            MaxBoxes = 1_000_000,
            MaxSamplesPerTrack = 1_000_000,
            MaxEditsPerTrack = 4096,
        }))
        .AddVideoDecoder(new Vp9DecoderFactory())
        .AddVideoDecoder(new H264DecoderFactory())
        .AddAudioDecoder(new OpusDecoderFactory())
        .AddAudioDecoder(new AacDecoderFactory())
        .Build();

    public static bool Recognizes(ReadOnlySpan<byte> bytes) => bytes is [0x1a, 0x45, 0xdf, 0xa3, ..]
        || (bytes.Length >= 8 && bytes.Slice(4, 4).SequenceEqual("ftyp"u8));

    public static ContainerMedia Decode(byte[] bytes, bool corsSameOrigin, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        try
        {
            return ReadAsync(bytes, corsSameOrigin, ct).GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or NotSupportedException or InvalidOperationException
            or ArgumentException or ArithmeticException or FormatException)
        {
            throw new MediaDecodeException("Cannot decode the media tracks.", ex);
        }
    }

    public static async Task<PlaybackSession> OpenAsync(IRandomAccessByteSource source, CancellationToken ct)
    {
        var options = new MediaOpenOptions { BufferBudgetBytes = ByteLimit, MaxPacketReads = 1_000_000, MaxFrameReads = 500_000 };
        return await Engine.OpenPlaybackAsync(source, inputOptions: options, cancellationToken: ct).ConfigureAwait(false);
    }

    public static DecodedImage ConvertPicture(VideoFrame picture, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(picture);
        var width = picture.Format.Width;
        var height = picture.Format.Height;
        var size = checked(width * height * 4);
        if (size > 64 << 20)
        {
            throw new MediaDecodeException("Picture exceeds the frame budget.");
        }

        var pixels = new byte[size];
        PackedRgbWriter.Write(picture, pixels, width * 4, PackedRgbLayout.Rgba32, SdrPreviewColorPolicy.Resolve(picture.Format), ct);
        return DecodedImage.FromBuffer(width, height, pixels);
    }

    private static async Task<ContainerMedia> ReadAsync(byte[] bytes, bool corsSameOrigin, CancellationToken ct)
    {
        await using var source = new RandomAccessStreamByteSource(new MemoryStream(bytes, writable: false));
        await using var player = await OpenAsync(source, ct).ConfigureAwait(false);
        var frames = new List<DecodedImage>();
        var starts = new List<double>();
        var samples = new List<float>();
        var rate = 0;
        var channels = 0;
        var end = 0d;
        long pixelBytes = 0;

        ValueTask Present(DecodedMediaFrame frame, CancellationToken token)
        {
            var origin = Seconds(player.Origin!.Value);
            if (frame.Video is { } picture)
            {
                var width = picture.Format.Width;
                var height = picture.Format.Height;
                var size = checked(width * height * 4);
                pixelBytes += size;
                if (pixelBytes + samples.Count * sizeof(float) > ByteLimit)
                {
                    throw new MediaDecodeException("Decoded video exceeds the media budget.");
                }

                frames.Add(ConvertPicture(picture, token));
                var start = Math.Max(0, Seconds(picture.Timestamp!.Value) - origin);
                starts.Add(start);
                var duration = picture.Duration!.Value;
                end = start + (double)duration.Value * duration.TimeBase.Numerator / duration.TimeBase.Denominator;
            }

            if (frame.Audio is { } audio)
            {
                if (rate != 0 && (rate != audio.Format.SampleRate || channels != audio.Format.Channels.Count))
                {
                    throw new MediaDecodeException("Audio format changed within a track.");
                }

                rate = audio.Format.SampleRate;
                channels = audio.Format.Channels.Count;
                var offset = checked((int)Math.Round(Math.Max(0, Seconds(audio.Timestamp!.Value) - origin) * rate) * channels);
                var block = MemoryMarshal.Cast<byte, float>(audio.GetPlane(0).Span);
                var length = checked(offset + block.Length);
                if (pixelBytes + (long)length * sizeof(float) > ByteLimit)
                {
                    throw new MediaDecodeException("Decoded audio exceeds the media budget.");
                }

                if (length > samples.Count)
                {
                    CollectionsMarshal.SetCount(samples, length);
                }

                block.CopyTo(CollectionsMarshal.AsSpan(samples)[offset..]);
            }

            return ValueTask.CompletedTask;
        }

        await player.AdvanceAsync(TimeSpan.FromHours(24), Present, ct).ConfigureAwait(false);
        if (!player.HasEnded || (frames.Count == 0 && samples.Count == 0))
        {
            throw new MediaDecodeException("Empty or overlong media.");
        }

        return new ContainerMedia(samples.Count == 0 ? null : new DecodedAudio(rate, channels, samples.ToArray()),
            frames.Count == 0 ? null : new DecodedVideo(CollectionsMarshal.AsSpan(starts), end, corsSameOrigin, index => frames[index]));
    }

    private static double Seconds(MediaTimestamp time) => (double)time.Value * time.TimeBase.Numerator / time.TimeBase.Denominator;
}
