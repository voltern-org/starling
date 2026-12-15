// SPDX-License-Identifier: Apache-2.0
using Starling.Common.Image;
using Starling.Common.Media;
using Starling.Dom;
using Starling.Dom.Media;

namespace Starling.Html.MediaCapture;

/// <summary>An audio track of a microphone that the host offers. Its one
/// consumer, such as a host mixer, pulls samples with <see cref="Read"/>.</summary>
public sealed class MicrophoneMediaStreamTrack : MediaStreamTrack
{
    private readonly Document _document;
    private readonly PixelScope _pixels;
    private long _position;
    private StreamAudioInput? _input;

    /// <summary>A track of <paramref name="device"/> for a page of
    /// <paramref name="document"/>. It reads from the samples pushed after it
    /// starts. The source counts a <paramref name="live"/> track as a user
    /// until it ends.</summary>
    internal MicrophoneMediaStreamTrack(AudioInputDevice device, string exposedDeviceId, string exposedGroupId, Document document, PixelScope pixels, bool live)
        : base("audio", device.Label, document, pixels)
    {
        ArgumentNullException.ThrowIfNull(exposedDeviceId);
        ArgumentNullException.ThrowIfNull(exposedGroupId);
        Device = device;
        ExposedDeviceId = exposedDeviceId;
        ExposedGroupId = exposedGroupId;
        _document = document;
        _pixels = pixels;
        _position = device.Source.Position;
        if (live)
        {
            device.Source.AddUser();
        }
    }

    /// <summary>The host's device.</summary>
    public AudioInputDevice Device { get; }

    /// <summary>The <c>deviceId</c> the page sees for <see cref="Device"/>.</summary>
    public string ExposedDeviceId { get; }

    /// <summary>The <c>groupId</c> the page sees for <see cref="Device"/>.</summary>
    public string ExposedGroupId { get; }

    public override MediaTrackSettings Settings => SettingsOf(Device, ExposedDeviceId, ExposedGroupId);

    /// <summary>The settings of <paramref name="device"/>. Samples are 32-bit floats.</summary>
    internal static MediaTrackSettings SettingsOf(AudioInputDevice device, string deviceId, string groupId) => new()
    {
        Kind = "audio",
        DeviceId = deviceId,
        GroupId = groupId,
        SampleRate = device.Source.SampleRate,
        SampleSize = 32,
        ChannelCount = device.Source.Channels,
    };

    /// <summary>The samples per second per channel.</summary>
    public int SampleRate => Device.Source.SampleRate;

    /// <summary>The samples of one frame.</summary>
    public int Channels => Device.Source.Channels;

    /// <summary>
    /// Copies the samples captured since the last read, whole frames of
    /// interleaved floats, into <paramref name="interleaved"/>. Returns the
    /// samples copied. A disabled track gives silence for the same samples. An
    /// ended track gives nothing. A reader that falls behind the source's
    /// capacity loses the oldest samples.
    /// </summary>
    public int Read(Span<float> interleaved)
    {
        if (ReadyState == MediaStreamTrackState.Ended)
        {
            return 0;
        }

        var count = Device.Source.Read(ref _position, interleaved);
        if (!Enabled)
        {
            interleaved[..count].Clear();
        }

        return count;
    }

    internal StreamAudioInput? Input => ReadyState == MediaStreamTrackState.Live && Enabled
        ? _input ??= new StreamAudioInput(Device.Source)
        : null;

    private protected override MediaStreamTrack CloneFromSource(bool live) =>
        new MicrophoneMediaStreamTrack(Device, ExposedDeviceId, ExposedGroupId, _document, _pixels, live);

    private protected override void SourceStopped() => Device.Source.RemoveUser();

    // Audio has no frames to paint: readers pull samples. The rendering
    // update still notices a source that ended.
    private protected override void Paint(double nowMs)
    {
        if (Device.Source.Ended)
        {
            EndBySource();
        }
    }
}
