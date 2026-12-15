// SPDX-License-Identifier: Apache-2.0
using Starling.Common.Image;
using Starling.Common.Media;
using Starling.Dom;
using Starling.Dom.Media;

namespace Starling.Html.MediaCapture;

/// <summary>A microphone stays in use until every live track and clone stops.</summary>
public sealed class MicrophoneMediaStreamTrack : AudioMediaStreamTrack
{
    private readonly Document _document;
    private readonly PixelScope _pixels;

    /// <summary>A track of <paramref name="device"/> for a page of
    /// <paramref name="document"/>. It reads from the samples pushed after it
    /// starts. The source counts a <paramref name="live"/> track as a user
    /// until it ends.</summary>
    internal MicrophoneMediaStreamTrack(AudioInputDevice device, string exposedDeviceId, string exposedGroupId, Document document, PixelScope pixels, bool live)
        : base(device.Label, device.Source, document, pixels, live)
    {
        ArgumentNullException.ThrowIfNull(exposedDeviceId);
        ArgumentNullException.ThrowIfNull(exposedGroupId);
        Device = device;
        ExposedDeviceId = exposedDeviceId;
        ExposedGroupId = exposedGroupId;
        _document = document;
        _pixels = pixels;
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

    private protected override MediaStreamTrack CloneFromSource(bool live) =>
        new MicrophoneMediaStreamTrack(Device, ExposedDeviceId, ExposedGroupId, _document, _pixels, live);
}

/// <summary>A live PCM track. Each recorder and stream player reads from its own position.</summary>
public abstract class AudioMediaStreamTrack : MediaStreamTrack
{
    private readonly AudioCaptureSource _source;
    private long _position;
    private StreamAudioInput? _input;

    private protected AudioMediaStreamTrack(string label, AudioCaptureSource source, Document? document, PixelScope pixels, bool live)
        : base("audio", label, document, pixels)
    {
        _source = source;
        _position = source.Position;
        if (live)
        {
            source.AddUser();
        }
    }

    /// <summary>The samples per second per channel.</summary>
    public int SampleRate => _source.SampleRate;

    /// <summary>The samples of one frame.</summary>
    public int Channels => _source.Channels;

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

        return ReadFrom(ref _position, interleaved);
    }

    /// <summary>Reads the source from <paramref name="position"/>, as <see cref="Read"/> does for a reader with its
    /// own cursor. Gives silence while the track is disabled.</summary>
    internal int ReadFrom(ref long position, Span<float> interleaved)
    {
        var count = _source.Read(ref position, interleaved);
        if (!Enabled)
        {
            interleaved[..count].Clear();
        }

        return count;
    }

    /// <summary>The source's write position, where a new reader starts.</summary>
    internal long SourcePosition => _source.Position;

    internal List<MicrophoneRecording> Recordings { get; } = [];

    internal StreamAudioInput? Input => ReadyState == MediaStreamTrackState.Live && Enabled
        ? _input ??= new StreamAudioInput(_source)
        : null;

    public override bool Enabled
    {
        get => base.Enabled;
        set
        {
            if (base.Enabled != value)
            {
                // Samples already captured belong to the previous state, even between rendering updates.
                PullRecordings();
                _input = null;
                base.Enabled = value;
            }
        }
    }

    private protected override void SourceStopped()
    {
        PullRecordings();
        _source.RemoveUser();
    }

    private protected override void Paint(double nowMs)
    {
        if (_source.Ended)
        {
            EndBySource();
            return;
        }

        PullRecordings();
    }

    private void PullRecordings()
    {
        foreach (var recording in Recordings.ToArray())
        {
            recording.Pull();
        }
    }
}
