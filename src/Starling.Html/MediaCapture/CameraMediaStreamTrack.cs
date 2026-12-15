// SPDX-License-Identifier: Apache-2.0
using Starling.Common.Image;
using Starling.Common.Media;
using Starling.Dom;

namespace Starling.Html.MediaCapture;

/// <summary>A video track of a camera that the host offers.</summary>
public sealed class CameraMediaStreamTrack : MediaStreamTrack
{
    private readonly Document _document;
    private readonly PixelScope _pixels;
    private long _capturedSequence;

    /// <summary>A track of <paramref name="device"/> for a page of
    /// <paramref name="document"/>. The source counts a <paramref name="live"/>
    /// track as a user until it ends.</summary>
    internal CameraMediaStreamTrack(VideoInputDevice device, string exposedDeviceId, Document document, PixelScope pixels, bool live)
        : base("video", device.Label, document, pixels)
    {
        ArgumentNullException.ThrowIfNull(exposedDeviceId);
        Device = device;
        ExposedDeviceId = exposedDeviceId;
        _document = document;
        _pixels = pixels;
        if (live)
        {
            device.Source.AddUser();
        }
    }

    /// <summary>The host's device.</summary>
    public VideoInputDevice Device { get; }

    /// <summary>The <c>deviceId</c> the page sees for <see cref="Device"/>.</summary>
    public string ExposedDeviceId { get; }

    private protected override MediaStreamTrack CloneFromSource(bool live) =>
        new CameraMediaStreamTrack(Device, ExposedDeviceId, _document, _pixels, live);

    private protected override void SourceStopped() => Device.Source.RemoveUser();

    private protected override void Paint(double nowMs)
    {
        if (Device.Source.Frame is { } frame && frame.Sequence != _capturedSequence)
        {
            _capturedSequence = frame.Sequence;
            AddFrame(frame.Image, nowMs);
        }
    }
}
