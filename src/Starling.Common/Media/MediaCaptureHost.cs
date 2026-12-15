// SPDX-License-Identifier: Apache-2.0
using Starling.Common.Image;

namespace Starling.Common.Media;

/// <summary>
/// The cameras a host offers to its pages. A page sees no device without a
/// host, and receives a device's frames only after
/// <see cref="RequestConsentAsync"/> grants them.
/// </summary>
public sealed class MediaCaptureHost
{
    /// <summary>The video inputs a page may ask for, in the order
    /// <c>enumerateDevices()</c> lists them. Called on the page's script thread
    /// at each request.</summary>
    public required Func<IReadOnlyList<VideoInputDevice>> VideoInputs { get; init; }

    /// <summary>Asks the user whether the page may capture the device. Called
    /// on the page's script thread. The task may complete on any thread. A
    /// faulted or canceled task denies the request.</summary>
    public required Func<MediaCaptureConsentRequest, CancellationToken, Task<bool>> RequestConsentAsync { get; init; }
}

/// <summary>A camera a host offers.</summary>
/// <param name="DeviceId">The host's stable identifier. Pages see a value
/// derived from it and their origin, never the identifier itself.</param>
/// <param name="Label">The name pages see once they have consent.</param>
/// <param name="Source">Receives the frames the host captures.</param>
public sealed record VideoInputDevice(string DeviceId, string Label, VideoCaptureSource Source);

/// <summary>A page's request to capture <paramref name="Device"/>.</summary>
/// <param name="Origin">The serialized origin of the requesting document.</param>
/// <param name="Device">The device the page asked for.</param>
public sealed record MediaCaptureConsentRequest(string Origin, VideoInputDevice Device);

/// <summary>A newest captured frame and its position in the source's sequence.</summary>
/// <param name="Image">Straight RGBA pixels. Immutable: neither side disposes them.</param>
/// <param name="Sequence">Increases by one for each pushed frame.</param>
public sealed record VideoCaptureFrame(DecodedImage Image, long Sequence);

/// <summary>
/// The frames of one camera. The host pushes frames from any thread. Each
/// rendering update of a page gives its live tracks of this source the
/// newest frame.
/// </summary>
public sealed class VideoCaptureSource
{
    private VideoCaptureFrame? _frame;
    private int _users;

    /// <summary>The newest frame, or null before the first.</summary>
    public VideoCaptureFrame? Frame => Volatile.Read(ref _frame);

    /// <summary>True while a live track of a page captures the source.</summary>
    public bool InUse => Volatile.Read(ref _users) > 0;

    /// <summary>Runs on the page's script thread when <see cref="InUse"/>
    /// changes, so the host can start or stop the camera.</summary>
    public event Action<VideoCaptureSource>? InUseChanged;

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
