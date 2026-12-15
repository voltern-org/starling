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
    internal InputDeviceInfo(string deviceId, MediaDeviceKind kind, string label, string groupId)
        : base(deviceId, kind, label, groupId)
    {
    }
}

/// <summary>
/// Media Capture and Streams §9.2 <c>MediaDevices</c> of one document: the
/// cameras the host offers, as far as the document may know them.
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
    private bool _cameraExposed;

    /// <summary>The devices of <paramref name="document"/>, whose serialized
    /// origin is <paramref name="origin"/>. Without a host the document sees no
    /// device. <paramref name="policyAllows"/> tells whether the document is
    /// allowed to use a policy-controlled feature such as <c>"camera"</c>.</summary>
    public MediaDevices(MediaCaptureHost? host, Document document, string origin, Func<string, bool> policyAllows)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(origin);
        ArgumentNullException.ThrowIfNull(policyAllows);
        _host = host;
        _document = document;
        _origin = origin;
        _policyAllows = policyAllows;
    }

    /// <summary>
    /// §9.2 "creating a list of device info objects". Before the document has
    /// consent for a camera, the list holds one camera with an empty id, label
    /// and group. After it, the list holds every camera. Cameras are absent
    /// when the document is not allowed to use <c>camera</c>.
    /// </summary>
    public IReadOnlyList<MediaDeviceInfo> EnumerateDevices()
    {
        if (_host is null || !_policyAllows("camera"))
        {
            return [];
        }

        var cameras = _host.VideoInputs();
        if (cameras.Count == 0)
        {
            return [];
        }

        if (!_cameraExposed)
        {
            return [new InputDeviceInfo("", MediaDeviceKind.Videoinput, "", "")];
        }

        var list = new List<MediaDeviceInfo>(cameras.Count);
        foreach (var camera in cameras)
        {
            list.Add(new InputDeviceInfo(ExposedId("device", camera.DeviceId), MediaDeviceKind.Videoinput, camera.Label, ExposedId("group", camera.DeviceId)));
        }

        return list;
    }

    /// <summary>
    /// The camera §9.3 <c>getUserMedia</c> selects: the one whose exposed id
    /// is <paramref name="deviceId"/>, else the first. Null when the host
    /// offers none, or none matches a <paramref name="deviceId"/> that
    /// <paramref name="exact"/> requires.
    /// </summary>
    public VideoInputDevice? SelectCamera(string? deviceId, bool exact)
    {
        if (_host is null)
        {
            return null;
        }

        var cameras = _host.VideoInputs();
        if (deviceId is not null)
        {
            foreach (var camera in cameras)
            {
                if (ExposedId("device", camera.DeviceId) == deviceId)
                {
                    return camera;
                }
            }

            if (exact)
            {
                return null;
            }
        }

        return cameras.Count > 0 ? cameras[0] : null;
    }

    /// <summary>True after <see cref="Close"/>: the document went away.</summary>
    public bool Closed => _lifetime.IsCancellationRequested;

    /// <summary>§9.3 "request permission to use": asks the host. A faulted or
    /// canceled request denies, and so does one that <see cref="Close"/>
    /// cancels. Never throws.</summary>
    public async Task<bool> RequestConsentAsync(VideoInputDevice camera, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(camera);
        if (_host is null || Closed)
        {
            return false;
        }

        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
            return await _host.RequestConsentAsync(new MediaCaptureConsentRequest(_origin, camera), linked.Token).ConfigureAwait(false)
                && !linked.IsCancellationRequested;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return false;
        }
    }

    /// <summary>§9.3 steps after consent: a stream with one live track of
    /// <paramref name="camera"/>. Later device lists expose every camera.
    /// Null after <see cref="Close"/>, so a late answer opens nothing.</summary>
    public MediaStream? OpenCamera(VideoInputDevice camera, PixelScope pixels)
    {
        ArgumentNullException.ThrowIfNull(camera);
        ArgumentNullException.ThrowIfNull(pixels);
        if (Closed)
        {
            return null;
        }

        _cameraExposed = true;
        return new MediaStream([new CameraMediaStreamTrack(camera, ExposedId("device", camera.DeviceId), _document, pixels, live: true)]);
    }

    /// <summary>The document went away: cancels the host's pending prompts and
    /// opens no camera afterwards. Ending its tracks is
    /// <see cref="MediaStreamTrack.EndAll"/>.</summary>
    public void Close() => _lifetime.Cancel();

    // §9.2: a device id is unique to the origin, so two origins cannot match
    // their lists. It hides the host's identifier.
    private string ExposedId(string purpose, string hostId)
    {
        var key = IdKeys.GetValue(_host!, static _ => RandomNumberGenerator.GetBytes(32));
        return Convert.ToHexStringLower(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes($"{purpose}\0{_origin}\0{hostId}")));
    }
}
