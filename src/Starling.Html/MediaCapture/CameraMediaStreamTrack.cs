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
    internal CameraMediaStreamTrack(VideoInputDevice device, string exposedDeviceId, string exposedGroupId, Document document, PixelScope pixels, bool live)
        : base("video", device.Label, document, pixels)
    {
        ArgumentNullException.ThrowIfNull(exposedDeviceId);
        ArgumentNullException.ThrowIfNull(exposedGroupId);
        Device = device;
        ExposedDeviceId = exposedDeviceId;
        ExposedGroupId = exposedGroupId;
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

    /// <summary>The <c>groupId</c> the page sees for <see cref="Device"/>.</summary>
    public string ExposedGroupId { get; }

    public override MediaTrackSettings Settings => SettingsOf(Device, ExposedDeviceId, ExposedGroupId);

    /// <summary>The settings of <paramref name="device"/>: its declared format,
    /// or else the size of its newest frame.</summary>
    internal static MediaTrackSettings SettingsOf(VideoInputDevice device, string deviceId, string groupId)
    {
        var (width, height) = device.Format is { } format ? (format.Width, format.Height)
            : device.Source.Frame is { } frame ? (frame.Image.Width, frame.Image.Height)
            : ((int?)null, (int?)null);
        return new MediaTrackSettings
        {
            Kind = "video",
            DeviceId = deviceId,
            GroupId = groupId,
            Width = width,
            Height = height,
            FrameRate = device.Format?.FrameRate,
        };
    }

    private protected override MediaStreamTrack CloneFromSource(bool live) =>
        new CameraMediaStreamTrack(Device, ExposedDeviceId, ExposedGroupId, _document, _pixels, live);

    private protected override void SourceStopped() => Device.Source.RemoveUser();

    private protected override void Paint(double nowMs)
    {
        if (Device.Source.Ended)
        {
            EndBySource();
            return;
        }

        if (Device.Source.Frame is { } frame && frame.Sequence != _capturedSequence)
        {
            _capturedSequence = frame.Sequence;
            AddFrame(frame.Image, nowMs);
        }
    }
}
