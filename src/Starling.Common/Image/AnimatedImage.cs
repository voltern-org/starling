// SPDX-License-Identifier: Apache-2.0
namespace Starling.Common.Image;

/// <summary>A sequence of composited raster frames shared by uses of one image URL.</summary>
public sealed class AnimatedImage : ImageSource, IDisposable
{
    private readonly DecodedImage[] _frames;
    private readonly double[] _ends;
    private readonly uint _playCount;
    private double? _start;
    private int _index;

    /// <summary>Takes ownership of the frames. A play count of zero repeats indefinitely.</summary>
    public AnimatedImage(DecodedImage[] frames, double[] durationsMs, uint playCount)
    {
        ArgumentNullException.ThrowIfNull(frames);
        ArgumentNullException.ThrowIfNull(durationsMs);
        if (frames.Length < 2 || durationsMs.Length != frames.Length)
        {
            throw new ArgumentException("An animation needs at least two frames and one duration per frame.", nameof(frames));
        }

        _frames = frames;
        _playCount = playCount;
        _ends = new double[frames.Length];
        var time = 0d;
        for (var i = 0; i < frames.Length; i++)
        {
            if (durationsMs[i] <= 0 || !double.IsFinite(durationsMs[i]))
            {
                throw new ArgumentOutOfRangeException(nameof(durationsMs));
            }

            time += durationsMs[i];
            _ends[i] = time;
            ByteSize += frames[i].ByteSize;
        }
    }

    public override NaturalSize Natural => _frames[0].Natural;
    public override long ByteSize { get; }
    public DecodedImage Current => _frames[_index];
    public bool Finished { get; private set; }

    // HTML canvas takes the default image, not the frame currently on screen.
    public override DecodedImage PixelsAtConcreteSize(double defaultWidth, double defaultHeight) => _frames[0];

    /// <summary>Samples the host clock in milliseconds. Returns true when the visible frame changed.</summary>
    public bool Advance(double nowMs)
    {
        _start ??= nowMs;
        var elapsed = Math.Max(0, nowMs - _start.Value);
        var period = _ends[^1];
        Finished = _playCount != 0 && elapsed >= period * _playCount;
        var previous = _index;
        var position = Array.BinarySearch(_ends, elapsed % period);
        _index = Finished ? _frames.Length - 1 : position < 0 ? ~position : position + 1;
        return previous != _index;
    }

    public void Dispose()
    {
        foreach (var frame in _frames)
        {
            frame.Dispose();
        }
    }
}
