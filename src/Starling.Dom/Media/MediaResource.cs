// SPDX-License-Identifier: Apache-2.0
using Starling.Common.Media;

namespace Starling.Dom.Media;

/// <summary>Decoded audio that starts at <paramref name="Start"/> seconds on the media timeline.</summary>
public readonly record struct AudioSpan(double Start, DecodedAudio Audio)
{
    public double End => Start + Audio.Duration;
}

/// <summary>
/// The media resource of a media element: a whole fetched file, a fetch still in progress, or a Media Source
/// Extensions source. The element reads its duration, buffered data and readiness only from here. A subclass that
/// changes calls <see cref="HtmlMediaElements.ResourceChanged"/>.
/// </summary>
public abstract class MediaResource
{
    /// <summary>True once the duration and track dimensions are known (HTML <c>HAVE_METADATA</c>).</summary>
    public abstract bool HasMetadata { get; }

    /// <summary>The length in seconds. NaN before metadata, and positive infinity for an unbounded stream.</summary>
    public abstract double Duration { get; }

    /// <summary>True when no more data will arrive, so playback may end at <see cref="Duration"/>.</summary>
    public abstract bool IsComplete { get; }

    internal virtual bool BufferFull => false;

    /// <summary>The ranges of decoded data in seconds, ordered and disjoint.</summary>
    public abstract IReadOnlyList<(double Start, double End)> BufferedRanges { get; }

    /// <summary>The ranges a seek may land in. The default is the whole duration once it is finite.</summary>
    public virtual IReadOnlyList<(double Start, double End)> SeekableRanges
        => double.IsFinite(Duration) && Duration >= 0 ? [(0, Duration)] : [];

    /// <summary>Decoded audio by time, ordered by start. Gaps have no audio. Audio threads read the returned list,
    /// so it must not change after it is returned.</summary>
    public abstract IReadOnlyList<AudioSpan> AudioSpans { get; }

    /// <summary>False once any response of the resource was opaque (a no-cors cross-origin response). Script must
    /// not read such content, so a capture of it is silent. May change from true to false while data arrives.</summary>
    public abstract bool CorsSameOrigin { get; }

    /// <summary>True when the resource has an audio track, which the media element lists once it has metadata.</summary>
    public virtual bool HasAudioTrack => AudioSpans.Count > 0;

    /// <summary>The decoded video track, or null when the resource has none.</summary>
    public virtual DecodedVideo? Video { get; init; }

    /// <summary>The video track's width in pixels, or 0 without video.</summary>
    public virtual int VideoWidth { get; init; }

    /// <summary>The video track's height in pixels, or 0 without video.</summary>
    public virtual int VideoHeight { get; init; }

    /// <summary>Runs when the media element seeks to <paramref name="position"/> seconds, outside the buffered
    /// ranges. A resource that can fetch from there, as with an HTTP range request, starts that fetch and calls
    /// <see cref="HtmlMediaElements.ResourceChanged"/> when data arrives. The seek waits for that data.</summary>
    public virtual void RequestData(double position)
    {
    }

    /// <summary>Runs when the media element drops this resource, as its load algorithm does.</summary>
    public virtual void Detach()
    {
    }
}
