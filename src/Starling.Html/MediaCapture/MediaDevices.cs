// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Starling.Common.Image;
using Starling.Common.Media;
using Starling.Dom;
using Starling.Dom.Events;

namespace Starling.Html.MediaCapture;

/// <summary>Media Capture and Streams §9.5 <c>MediaDeviceKind</c>.</summary>
public enum MediaDeviceKind
{
    Audioinput,
    Audiooutput,
    Videoinput,
}

/// <summary>Media Capture and Streams §9.2.1 <c>MediaDeviceInfo</c>.</summary>
public class MediaDeviceInfo
{
    private protected MediaDeviceInfo(string deviceId, MediaDeviceKind kind, string label, string groupId)
    {
        DeviceId = deviceId;
        Kind = kind;
        Label = label;
        GroupId = groupId;
    }

    /// <summary>The device's identifier for this origin. Empty before consent.</summary>
    public string DeviceId { get; }

    public MediaDeviceKind Kind { get; }

    /// <summary>The device name. Empty before consent.</summary>
    public string Label { get; }

    /// <summary>The identifier of the physical device for this origin. Empty before consent.</summary>
    public string GroupId { get; }
}

/// <summary>Media Capture and Streams §9.2.2 <c>InputDeviceInfo</c>: a camera
/// or a microphone.</summary>
public sealed class InputDeviceInfo : MediaDeviceInfo
{
    internal InputDeviceInfo(string deviceId, MediaDeviceKind kind, string label, string groupId, MediaTrackSettings? settings)
        : base(deviceId, kind, label, groupId)
    {
        Settings = settings;
    }

    /// <summary>The settings the device captures with, each its only
    /// capability. Null before consent.</summary>
    public MediaTrackSettings? Settings { get; }
}

/// <summary>Media Capture and Streams §9.4 <c>DeviceChangeEvent</c>.</summary>
public sealed class DeviceChangeEvent : Event
{
    public DeviceChangeEvent(string type, IReadOnlyList<MediaDeviceInfo> devices, EventInit init = default)
        : base(type, init)
    {
        ArgumentNullException.ThrowIfNull(devices);
        Devices = devices;
    }

    /// <summary>The devices the page may now see, as <c>enumerateDevices()</c> lists them.</summary>
    public IReadOnlyList<MediaDeviceInfo> Devices { get; }
}

/// <summary>A device <c>getUserMedia</c> opens, and the constraints its track starts with.</summary>
public sealed record DeviceRequest<T>(T Device, MediaTrackConstraints Constraints)
    where T : class;

/// <summary>The device §9.3 <c>getUserMedia</c> selects for one kind.</summary>
public abstract record DeviceSelection<T>
    where T : class
{
    private DeviceSelection()
    {
    }

    /// <summary>The device that best satisfies the constraints.</summary>
    public sealed record Found(T Device) : DeviceSelection<T>;

    /// <summary>Devices exist, but none satisfies the required constraints.
    /// <paramref name="Constraint"/> names one that all failed, or is empty.</summary>
    public sealed record Overconstrained(string Constraint) : DeviceSelection<T>;

    /// <summary>The host offers no device of the kind.</summary>
    public sealed record NoDevice : DeviceSelection<T>;
}

/// <summary>
/// Media Capture and Streams §9.2 <c>MediaDevices</c> of one document: the
/// cameras and microphones the host offers, as far as the document may know them.
/// </summary>
public sealed class MediaDevices : EventTarget
{
    // A random key for each host instance, so two hosts that name a device
    // alike still give pages different ids.
    private static readonly ConditionalWeakTable<MediaCaptureHost, byte[]> IdKeys = [];

    private readonly MediaCaptureHost? _host;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Document _document;
    private readonly string _origin;
    private readonly Func<string, bool> _policyAllows;
    private readonly Action<Action> _queueTask;
    private bool _cameraExposed;
    private bool _microphoneExposed;
    private Action? _whenVisible;
    private Action? _whenFocused;
    private bool _pendingChange;

    // §9.2 [[storedDeviceList]]: the host's devices at the last device change.
    private IReadOnlyList<AudioInputDevice> _storedMicrophones = [];
    private IReadOnlyList<VideoInputDevice> _storedCameras = [];

    /// <summary>The devices of <paramref name="document"/>, whose serialized
    /// origin is <paramref name="origin"/>. Without a host the document sees no
    /// device. <paramref name="policyAllows"/> tells whether the document is
    /// allowed to use a policy-controlled feature such as <c>"camera"</c>.
    /// <paramref name="queueTask"/> queues a task on the document's event
    /// loop from any thread. Construct it on the script thread.</summary>
    public MediaDevices(MediaCaptureHost? host, Document document, string origin, Func<string, bool> policyAllows, Action<Action> queueTask)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(origin);
        ArgumentNullException.ThrowIfNull(policyAllows);
        ArgumentNullException.ThrowIfNull(queueTask);
        _host = host;
        _document = document;
        _origin = origin;
        _policyAllows = policyAllows;
        _queueTask = queueTask;
        document.ViewActivated += OnViewActivated;
        if (host is not null)
        {
            _storedMicrophones = [.. host.AudioInputs()];
            _storedCameras = [.. host.VideoInputs()];
            host.DevicesChanged += OnDevicesChanged;
        }
    }

    /// <summary>
    /// §9.2 "creating a list of device info objects": microphones, then
    /// cameras. Before the document has consent for a kind, the list holds one
    /// device of that kind with an empty id, label and group. After it, the
    /// list holds every device of that kind. A kind is absent when the
    /// document is not allowed to use its feature.
    /// </summary>
    public IReadOnlyList<MediaDeviceInfo> EnumerateDevices() =>
        _host is null ? [] : DeviceInfos(_host.AudioInputs(), _host.VideoInputs());

    // §9.2 "creating a list of device info objects" for the given devices.
    private List<MediaDeviceInfo> DeviceInfos(IReadOnlyList<AudioInputDevice> microphones, IReadOnlyList<VideoInputDevice> cameras)
    {
        var list = new List<MediaDeviceInfo>();
        if (_policyAllows("microphone"))
        {
            Append(list, MediaDeviceKind.Audioinput, microphones, static d => (d.DeviceId, d.Label), MicrophoneSettings, _microphoneExposed);
        }

        if (_policyAllows("camera"))
        {
            Append(list, MediaDeviceKind.Videoinput, cameras, static d => (d.DeviceId, d.Label), CameraSettings, _cameraExposed);
        }

        return list;
    }

    private void OnDevicesChanged() => _queueTask(NotifyDeviceChange);

    public void WhenVisible(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (_document.Hidden)
        {
            _whenVisible += action;
            return;
        }

        action();
    }

    public void WhenFocused(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        // Only a top-level document receives the capture host.
        if (!_document.HasFocus())
        {
            _whenFocused += action;
            return;
        }

        action();
    }

    private void OnViewActivated()
    {
        if (_pendingChange || _whenVisible is not null || _whenFocused is not null)
        {
            _queueTask(ResumeRequests);
        }
    }

    private void ResumeRequests()
    {
        if (Closed)
        {
            return;
        }

        if (!_document.Hidden)
        {
            if (_pendingChange)
            {
                NotifyDeviceChange();
            }

            var visible = _whenVisible;
            _whenVisible = null;
            visible?.Invoke();
        }

        if (_document.HasFocus())
        {
            var focused = _whenFocused;
            _whenFocused = null;
            focused?.Invoke();
        }
    }

    // §9.2 "device change notification steps". The list compares devices as
    // the document may see them now, so consent alone fires no event, and
    // neither do changes the document may not see.
    private void NotifyDeviceChange()
    {
        if (_host is null || Closed)
        {
            return;
        }

        _pendingChange = _document.Hidden;
        if (_pendingChange)
        {
            return;
        }

        var microphones = _host.AudioInputs();
        var cameras = _host.VideoInputs();
        var last = DeviceInfos(_storedMicrophones, _storedCameras);
        var next = DeviceInfos(microphones, cameras);
        if (Same(last, next))
        {
            return;
        }

        _storedMicrophones = [.. microphones];
        _storedCameras = [.. cameras];
        DispatchEvent(new DeviceChangeEvent("devicechange", next) { IsTrusted = true });
    }

    private static bool Same(List<MediaDeviceInfo> first, List<MediaDeviceInfo> second)
    {
        if (first.Count != second.Count)
        {
            return false;
        }

        for (var index = 0; index < first.Count; index++)
        {
            var (a, b) = (first[index], second[index]);
            if (a.Kind != b.Kind || a.DeviceId != b.DeviceId || a.Label != b.Label || a.GroupId != b.GroupId)
            {
                return false;
            }
        }

        return true;
    }

    private MediaTrackSettings CameraSettings(VideoInputDevice device) =>
        CameraMediaStreamTrack.SettingsOf(device, ExposedId("device", device.DeviceId), ExposedId("group", device.DeviceId));

    private MediaTrackSettings MicrophoneSettings(AudioInputDevice device) =>
        MicrophoneMediaStreamTrack.SettingsOf(device, ExposedId("device", device.DeviceId), ExposedId("group", device.DeviceId));

    private void Append<T>(List<MediaDeviceInfo> list, MediaDeviceKind kind, IReadOnlyList<T> devices, Func<T, (string Id, string Label)> describe,
        Func<T, MediaTrackSettings> settings, bool exposed)
    {
        if (devices.Count == 0)
        {
            return;
        }

        if (!exposed)
        {
            list.Add(new InputDeviceInfo("", kind, "", "", null));
            return;
        }

        foreach (var device in devices)
        {
            var (id, label) = describe(device);
            list.Add(new InputDeviceInfo(ExposedId("device", id), kind, label, ExposedId("group", id), settings(device)));
        }
    }

    /// <summary>§9.3 <c>getUserMedia</c> device selection for a camera: the
    /// first of the host's cameras with the smallest fitness distance to
    /// <paramref name="constraints"/>.</summary>
    public DeviceSelection<VideoInputDevice> SelectCamera(MediaTrackConstraints constraints) =>
        Select(_host?.VideoInputs() ?? [], CameraSettings, constraints);

    /// <summary>§9.3 device selection for a microphone, by the rules of
    /// <see cref="SelectCamera"/>.</summary>
    public DeviceSelection<AudioInputDevice> SelectMicrophone(MediaTrackConstraints constraints) =>
        Select(_host?.AudioInputs() ?? [], MicrophoneSettings, constraints);

    private static DeviceSelection<T> Select<T>(IReadOnlyList<T> devices, Func<T, MediaTrackSettings> settings, MediaTrackConstraints constraints)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(constraints);
        if (devices.Count == 0)
        {
            return new DeviceSelection<T>.NoDevice();
        }

        var candidates = new MediaTrackSettings[devices.Count];
        for (var index = 0; index < devices.Count; index++)
        {
            candidates[index] = settings(devices[index]);
        }

        return MediaConstraintSelection.Select(candidates, constraints) switch
        {
            MediaSettingsSelection.Selected selected => new DeviceSelection<T>.Found(devices[selected.Index]),
            MediaSettingsSelection.Overconstrained failed => new DeviceSelection<T>.Overconstrained(failed.Constraint),
            _ => throw new InvalidOperationException(),
        };
    }

    /// <summary>True after <see cref="Close"/>: the document went away.</summary>
    public bool Closed => _lifetime.IsCancellationRequested;

    /// <summary>§9.3 "request permission to use": one prompt for every
    /// device of the request. A faulted or canceled request denies, and so
    /// does one that <see cref="Close"/> cancels. Never throws.</summary>
    public async Task<bool> RequestConsentAsync(VideoInputDevice? camera, AudioInputDevice? microphone, CancellationToken cancellationToken)
    {
        if (_host is null || Closed)
        {
            return false;
        }

        var request = new MediaCaptureConsentRequest(_origin, camera, microphone);
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
            return await _host.RequestConsentAsync(request, linked.Token).ConfigureAwait(false)
                && !linked.IsCancellationRequested;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return false;
        }
    }

    /// <summary>§9.3 steps after consent: a stream with a live track of the
    /// microphone, then of the camera, for each one that is not null. Each
    /// track starts with the constraints of its kind. Later device lists
    /// expose every device of each kind opened. Null after
    /// <see cref="Close"/>, so a late answer opens nothing.</summary>
    public MediaStream? Open(DeviceRequest<VideoInputDevice>? camera, DeviceRequest<AudioInputDevice>? microphone, PixelScope pixels)
    {
        ArgumentNullException.ThrowIfNull(pixels);
        if (Closed)
        {
            return null;
        }

        var tracks = new List<MediaStreamTrack>(2);
        if (microphone is not null)
        {
            _microphoneExposed = true;
            var id = microphone.Device.DeviceId;
            var track = new MicrophoneMediaStreamTrack(microphone.Device, ExposedId("device", id), ExposedId("group", id), _document, pixels, live: true);
            track.StartWith(microphone.Constraints);
            tracks.Add(track);
        }

        if (camera is not null)
        {
            _cameraExposed = true;
            var id = camera.Device.DeviceId;
            var track = new CameraMediaStreamTrack(camera.Device, ExposedId("device", id), ExposedId("group", id), _document, pixels, live: true);
            track.StartWith(camera.Constraints);
            tracks.Add(track);
        }

        return new MediaStream(tracks);
    }

    /// <summary>The document went away: cancels the host's pending prompts and
    /// opens no device afterwards. Ending its tracks is
    /// <see cref="MediaStreamTrack.EndAll"/>.</summary>
    public void Close()
    {
        _document.ViewActivated -= OnViewActivated;
        _whenVisible = null;
        _whenFocused = null;
        _lifetime.Cancel();
        if (_host is not null)
        {
            _host.DevicesChanged -= OnDevicesChanged;
        }
    }

    // §9.2: a device id is unique to the origin, so two origins cannot match
    // their lists. It hides the host's identifier.
    private string ExposedId(string purpose, string hostId)
    {
        var key = IdKeys.GetValue(_host!, static _ => RandomNumberGenerator.GetBytes(32));
        return Convert.ToHexStringLower(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes($"{purpose}\0{_origin}\0{hostId}")));
    }
}
