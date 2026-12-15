// SPDX-License-Identifier: Apache-2.0
using Starling.Common.Image;

namespace Starling.Common.Media;

/// <summary>
/// A video track at a constant frame rate. Frame <c>k</c> shows from <c>k * FrameDuration</c> seconds until the
/// next frame starts, and the last frame shows until the end. Frames decode when first shown.
/// </summary>
public sealed class DecodedVideo
{
    private readonly Func<int, DecodedImage?> _decodeFrame;
    private readonly Lock _gate = new();
    private volatile int _frameCount;
    private int _shownIndex = -1;
    private DecodedImage? _shown;

    /// <summary>Holds a track whose frames <paramref name="decodeFrame"/> decodes on demand.</summary>
    /// <param name="frameCount">The number of frames. Must be positive.</param>
    /// <param name="frameDuration">The seconds each frame shows. Must be positive and finite.</param>
    /// <param name="corsSameOrigin">False when the resource came from an opaque response, so its frames taint a
    /// canvas.</param>
    /// <param name="decodeFrame">Decodes a frame by index, or gives null when its data does not decode. It runs on
    /// the thread that asks for the frame.</param>
    public DecodedVideo(int frameCount, double frameDuration, bool corsSameOrigin, Func<int, DecodedImage?> decodeFrame)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(frameCount);
        if (!double.IsFinite(frameDuration) || frameDuration <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(frameDuration), frameDuration, "The frame duration must be positive and finite.");
        }

        ArgumentNullException.ThrowIfNull(decodeFrame);
        _frameCount = frameCount;
        FrameDuration = frameDuration;
        CorsSameOrigin = corsSameOrigin;
        _decodeFrame = decodeFrame;
    }

    /// <summary>The number of frames. It grows while a progressive fetch adds frames.</summary>
    public int FrameCount => _frameCount;

    /// <summary>The seconds each frame shows.</summary>
    public double FrameDuration { get; }

    /// <summary>False when the resource came from an opaque response.</summary>
    public bool CorsSameOrigin { get; }

    /// <summary>The track length in seconds.</summary>
    public double Duration => FrameCount * FrameDuration;

    /// <summary>The index of the frame that shows at <paramref name="seconds"/>, clamped to the track.</summary>
    public int FrameIndexAt(double seconds)
    {
        if (!(seconds > 0))
        {
            return 0;
        }

        // A position at a frame's start time selects that frame, even when the division rounds just below it.
        var count = FrameCount;
        var index = Math.Floor((seconds / FrameDuration) + 1e-9);
        return index >= count ? count - 1 : (int)index;
    }

    /// <summary>Raises <see cref="FrameCount"/> to <paramref name="frameCount"/> once the frames before it can
    /// decode, as a fetch that is still running delivers them. A smaller count changes nothing.</summary>
    public void Extend(int frameCount)
    {
        lock (_gate)
        {
            if (frameCount > _frameCount)
            {
                _frameCount = frameCount;
            }
        }
    }

    /// <summary>
    /// The pixels of the frame that shows at <paramref name="seconds"/>. A frame that does not decode keeps the
    /// last frame shown. Null when no frame has decoded yet. The caller must not dispose the result.
    /// </summary>
    public DecodedImage? FrameAt(double seconds)
    {
        var index = FrameIndexAt(seconds);
        lock (_gate)
        {
            if (index != _shownIndex)
            {
                // A replaced frame is not disposed: a retained display list can still draw it.
                _shown = _decodeFrame(index) ?? _shown;
                _shownIndex = index;
            }

            return _shown;
        }
    }
}
