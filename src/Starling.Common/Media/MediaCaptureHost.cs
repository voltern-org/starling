// SPDX-License-Identifier: Apache-2.0
using Starling.Common.Image;

namespace Starling.Common.Media;

/// <summary>
/// The cameras and microphones a host offers to its pages. A page sees no
/// device without a host, and receives a device's media only after
/// <see cref="RequestConsentAsync"/> grants it.
/// </summary>
public sealed class MediaCaptureHost
{
    /// <summary>The video inputs a page may ask for, in the order
    /// <c>enumerateDevices()</c> lists them. Called on the page's script thread
    /// at each request.</summary>
    public required Func<IReadOnlyList<VideoInputDevice>> VideoInputs { get; init; }

    /// <summary>The audio inputs a page may ask for, in the order
    /// <c>enumerateDevices()</c> lists them. Called on the page's script thread
    /// at each request.</summary>
    public required Func<IReadOnlyList<AudioInputDevice>> AudioInputs { get; init; }

    /// <summary>Asks the user whether the page may capture the device. Called
    /// on the page's script thread. The task may complete on any thread. A
    /// faulted or canceled task denies the request.</summary>
    public required Func<MediaCaptureConsentRequest, CancellationToken, Task<bool>> RequestConsentAsync { get; init; }

    /// <summary>Runs on the thread that calls <see cref="NotifyDevicesChanged"/>.</summary>
    public event Action? DevicesChanged;

    /// <summary>Tells pages that <see cref="VideoInputs"/> or
    /// <see cref="AudioInputs"/> may now return other devices. Call from any
    /// thread. Pages whose visible device list changed get a
    /// <c>devicechange</c> event.</summary>
    public void NotifyDevicesChanged() => DevicesChanged?.Invoke();
}

/// <summary>A camera a host offers.</summary>
/// <param name="DeviceId">The host's stable identifier. Pages see a value
/// derived from it and their origin, never the identifier itself.</param>
/// <param name="Label">The name pages see once they have consent.</param>
/// <param name="Source">Receives the frames the host captures.</param>
public sealed record VideoInputDevice(string DeviceId, string Label, VideoCaptureSource Source)
{
    /// <summary>The frames the camera captures, which pages see as its
    /// settings and capabilities. Null when the host does not say: pages then
    /// see the size of the newest frame, and no frame rate.</summary>
    public VideoCaptureFormat? Format { get; init; }
}

/// <summary>The size and rate of a camera's frames.</summary>
/// <param name="Width">Pixels. Positive.</param>
/// <param name="Height">Pixels. Positive.</param>
/// <param name="FrameRate">Frames per second. Positive.</param>
public sealed record VideoCaptureFormat(int Width, int Height, double FrameRate);

/// <summary>A microphone a host offers.</summary>
/// <param name="DeviceId">The host's stable identifier. Pages see a value
/// derived from it and their origin, never the identifier itself.</param>
/// <param name="Label">The name pages see once they have consent.</param>
/// <param name="Source">Receives the samples the host captures.</param>
public sealed record AudioInputDevice(string DeviceId, string Label, AudioCaptureSource Source);

/// <summary>A page's request to capture a camera, a microphone or both.
/// One prompt answers for every device it names.</summary>
public sealed record MediaCaptureConsentRequest
{
    /// <summary>A request for <paramref name="camera"/>, <paramref name="microphone"/>
    /// or both. Throws <see cref="ArgumentException"/> when both are null.</summary>
    public MediaCaptureConsentRequest(string origin, VideoInputDevice? camera, AudioInputDevice? microphone)
    {
        ArgumentNullException.ThrowIfNull(origin);
        if (camera is null && microphone is null)
        {
            throw new ArgumentException("A consent request names at least one device.");
        }

        Origin = origin;
        Camera = camera;
        Microphone = microphone;
    }

    /// <summary>The serialized origin of the requesting document.</summary>
    public string Origin { get; }

    /// <summary>The camera the page asked for, or null.</summary>
    public VideoInputDevice? Camera { get; }

    /// <summary>The microphone the page asked for, or null.</summary>
    public AudioInputDevice? Microphone { get; }
}

/// <summary>A newest captured frame and its position in the source's sequence.</summary>
/// <param name="Image">Straight RGBA pixels. Immutable: neither side disposes them.</param>
/// <param name="Sequence">Increases by one for each pushed frame.</param>
public sealed record VideoCaptureFrame(DecodedImage Image, long Sequence);

/// <summary>Counts the live page tracks of one device, so the host can start
/// and stop it.</summary>
public abstract class MediaCaptureSource
{
    private int _users;
    private int _ended;

    private protected MediaCaptureSource()
    {
    }

    /// <summary>True after <see cref="End"/>.</summary>
    public bool Ended => Volatile.Read(ref _ended) != 0;

    /// <summary>The host calls this from any thread when the device is gone
    /// for good, as when it is unplugged. At its next rendering update, each
    /// page ends its live tracks of the source with an <c>ended</c> event. A
    /// source never restarts: offer a new one for a device that returns.</summary>
    public void End() => Volatile.Write(ref _ended, 1);

    /// <summary>True while a live track of a page captures the source.</summary>
    public bool InUse => Volatile.Read(ref _users) > 0;

    /// <summary>Runs on the page's script thread when <see cref="InUse"/>
    /// changes, so the host can start or stop the device.</summary>
    public event Action<MediaCaptureSource>? InUseChanged;

    /// <summary>Starling calls this when a track starts capturing the source.</summary>
    public void AddUser()
    {
        if (Interlocked.Increment(ref _users) == 1)
        {
            InUseChanged?.Invoke(this);
        }
    }

    /// <summary>Starling calls this when a track that called
    /// <see cref="AddUser"/> ends.</summary>
    public void RemoveUser()
    {
        if (Interlocked.Decrement(ref _users) == 0)
        {
            InUseChanged?.Invoke(this);
        }
    }
}

/// <summary>
/// The frames of one camera. The host pushes frames from any thread. Each
/// rendering update of a page gives its live tracks of this source the
/// newest frame.
/// </summary>
public sealed class VideoCaptureSource : MediaCaptureSource
{
    private VideoCaptureFrame? _frame;

    /// <summary>The newest frame, or null before the first.</summary>
    public VideoCaptureFrame? Frame => Volatile.Read(ref _frame);

    /// <summary>Makes <paramref name="image"/> the newest frame. Starling keeps
    /// it as long as a page shows it: do not change or dispose its pixels.</summary>
    public void PushFrame(DecodedImage image)
    {
        ArgumentNullException.ThrowIfNull(image);
        VideoCaptureFrame? current;
        do
        {
            current = Volatile.Read(ref _frame);
        }
        while (Interlocked.CompareExchange(ref _frame, new VideoCaptureFrame(image, (current?.Sequence ?? 0) + 1), current) != current);
    }
}

/// <summary>
/// The samples of one microphone: interleaved 32-bit float samples from -1 to
/// 1. The host pushes samples from any thread. The source keeps the newest
/// <see cref="CapacityFrames"/> frames, and each track reads them from its own
/// position.
/// </summary>
public sealed class AudioCaptureSource : MediaCaptureSource
{
    private readonly Lock _gate = new();
    private readonly float[] _ring;
    private long _written;

    /// <summary>A source of <paramref name="channels"/> channels at
    /// <paramref name="sampleRate"/> Hz that keeps <paramref name="capacityFrames"/>
    /// frames for readers that fall behind.</summary>
    public AudioCaptureSource(int sampleRate, int channels, int capacityFrames)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(channels);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacityFrames);
        SampleRate = sampleRate;
        Channels = channels;
        CapacityFrames = capacityFrames;
        _ring = new float[checked(capacityFrames * channels)];
    }

    public int SampleRate { get; }

    public int Channels { get; }

    public int CapacityFrames { get; }

    /// <summary>Appends whole frames of interleaved samples. Throws
    /// <see cref="ArgumentException"/> for a partial frame.</summary>
    public void PushSamples(ReadOnlySpan<float> interleaved)
    {
        if (interleaved.Length % Channels != 0)
        {
            throw new ArgumentException("The samples end inside a frame.", nameof(interleaved));
        }

        lock (_gate)
        {
            // Only the newest samples that fit the ring survive.
            var skip = Math.Max(0, interleaved.Length - _ring.Length);
            var write = (int)((_written + skip) % _ring.Length);
            var rest = interleaved[skip..];
            var first = Math.Min(rest.Length, _ring.Length - write);
            rest[..first].CopyTo(_ring.AsSpan(write));
            rest[first..].CopyTo(_ring);
            _written += interleaved.Length;
        }
    }

    /// <summary>Copies the samples after <paramref name="position"/>, a count of
    /// samples, into <paramref name="destination"/> and advances it. A reader
    /// that fell behind the ring skips to its oldest sample. Returns the samples
    /// copied, a whole number of frames.</summary>
    public int Read(ref long position, Span<float> destination)
    {
        lock (_gate)
        {
            position = Math.Max(position, _written - _ring.Length);
            var available = _written - position;
            var count = (int)Math.Min(available, destination.Length - (destination.Length % Channels));
            var start = (int)(position % _ring.Length);
            var first = Math.Min(count, _ring.Length - start);
            _ring.AsSpan(start, first).CopyTo(destination);
            _ring.AsSpan(0, count - first).CopyTo(destination[first..]);
            position += count;
            return count;
        }
    }

    /// <summary>The position of the next sample the host pushes.</summary>
    public long Position
    {
        get
        {
            lock (_gate)
            {
                return _written;
            }
        }
    }
}
