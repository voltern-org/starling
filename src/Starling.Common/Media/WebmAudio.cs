// SPDX-License-Identifier: Apache-2.0
namespace Starling.Common.Media;

/// <summary>The first audio track that a WebM Tracks element describes.</summary>
/// <param name="CodecId">The Matroska codec ID.</param>
/// <param name="Channels">The channel count, from 1 to 255.</param>
/// <param name="SampleRate">The sampling frequency in hertz.</param>
/// <param name="CodecPrivate">The track's codec initialization data.</param>
public sealed record WebmAudioTrackHeader(string CodecId, int Channels, double SampleRate, ReadOnlyMemory<byte> CodecPrivate);

/// <summary>One compressed frame of a WebM audio track.</summary>
/// <param name="Start">The frame's timestamp in seconds, not below zero.</param>
/// <param name="Data">The frame data, after lacing is removed.</param>
public readonly record struct WebmAudioPacket(double Start, ReadOnlyMemory<byte> Data);

/// <summary>The audio of WebM bytes: the first audio track's header and its frames in file order.</summary>
/// <param name="Audio">The audio track, or null when the Tracks element lists none.</param>
/// <param name="HasVideo">True when the Tracks element lists a video track.</param>
/// <param name="Packets">The audio frames. Empty for bytes that hold no cluster.</param>
/// <param name="Duration">The Segment Information duration in seconds, or null when the bytes give none, as for a
/// live stream.</param>
public sealed record WebmAudioContent(
    WebmAudioTrackHeader? Audio,
    bool HasVideo,
    IReadOnlyList<WebmAudioPacket> Packets,
    double? Duration);
