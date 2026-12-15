// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Common.Media;
using Starling.Dom;
using Starling.Html.Canvas;
using Starling.Html.MediaCapture;
using Starling.Js.Hosting;
using Starling.Js.Runtime;
using Starling.Net.Permissions;
using MediaStreamTrack = Starling.Html.MediaCapture.MediaStreamTrack;

namespace Starling.Bindings;

/// <summary>Media Capture and Streams <c>MediaStream</c> and
/// <c>MediaStreamTrack</c>, and Media Capture from DOM Elements canvas capture.</summary>
internal static class MediaCaptureBinding
{
    private static readonly ConditionalWeakTable<JsRealm, StrongBox<MediaCaptureHost?>> Hosts = new();
    private static readonly ConditionalWeakTable<JsRealm, MediaDevices> Devices = new();

    /// <summary>Defines the interfaces in a window realm. Runs after the
    /// canvas bindings, which define <c>HTMLCanvasElement</c>.
    /// <paramref name="host"/> offers the window's cameras, or null for none.</summary>
    public static void Install(JsRealm realm, MediaCaptureHost? host)
    {
        Hosts.AddOrUpdate(realm, new StrongBox<MediaCaptureHost?>(host));
        MediaCaptureBindings.Install(realm);
        RegisterEventTarget<MediaStream>(realm);
        RegisterEventTarget<MediaStreamTrack>(realm);
        RegisterEventTarget<MediaDevices>(realm);
    }

    /// <summary>The <c>MediaDevices</c> of the realm's window, one per realm.</summary>
    internal static MediaDevices DevicesFor(JsRealm realm) => Devices.GetValue(realm, static realm =>
    {
        var document = WindowBinding.AssociatedDocument(realm);
        var host = Hosts.TryGetValue(realm, out var box) ? box.Value : null;
        return new MediaDevices(host, document, WindowProxies.OriginOf(realm).Serialize(),
            feature => DocumentPermissionsPolicies.IsAllowedToUse(document, PolicyControlledFeatures.FromToken(feature)));
    });

    /// <summary>HTML "unloading document cleanup steps" for the realm's window:
    /// cancels pending camera prompts and ends every live track, so no camera
    /// stays in use and a late consent opens nothing.</summary>
    internal static void Shutdown(JsRealm realm, Document document)
    {
        if (Devices.TryGetValue(realm, out var devices))
        {
            devices.Close();
        }

        MediaStreamTrack.EndAll(document);
    }

    private static void RegisterEventTarget<T>(JsRealm realm) where T : Dom.Events.EventTarget =>
        IdlInterfaces.RegisterWrapper<T>(realm, (prototype, target) =>
        {
            var wrapper = new IdlInterfaces.PlatformObject(realm, prototype, target);
            EventTargetBinding.BindWrapper(wrapper, target);
            return wrapper;
        });
}

internal static partial class MediaCaptureBindings
{
    // Media Capture and Streams §4.2.1: the overloads take nothing, a stream
    // whose tracks to share, or a sequence of tracks.
    private static partial Func<MediaStream> ConstructMediaStream(JsRealm realm, JsValue[] args)
    {
        var value = IdlMarshal.Argument(args, 0);
        IReadOnlyList<MediaStreamTrack> tracks;
        if (value.IsUndefined)
        {
            tracks = [];
        }
        else if (IdlInterfaces.Unwrap<MediaStream>(value) is { } stream)
        {
            tracks = stream.Tracks.ToArray();
        }
        else
        {
            tracks = IdlMarshal.ToSequence(realm, value, item => IdlMarshal.ToInterface<MediaStreamTrack>(realm, item, "MediaStreamTrack"));
        }

        return () => new MediaStream(tracks);
    }

    private static partial JsValue MediaStreamGetAudioTracks(JsRealm realm, MediaStream self, JsObject wrapper) => Tracks(realm, self, "audio");

    private static partial JsValue MediaStreamGetVideoTracks(JsRealm realm, MediaStream self, JsObject wrapper) => Tracks(realm, self, "video");

    private static partial JsValue MediaStreamGetTracks(JsRealm realm, MediaStream self, JsObject wrapper) => Tracks(realm, self, null);

    private static JsValue Tracks(JsRealm realm, MediaStream self, string? kind)
    {
        var items = new List<JsValue>(self.Tracks.Count);
        foreach (var track in self.Tracks)
        {
            if (kind is null || track.Kind == kind)
            {
                items.Add(IdlInterfaces.Wrap(realm, track));
            }
        }

        return NodeBindings.MakeArray(realm, items);
    }

    // A canvas source has no constrainable property with a range to report.
    private static partial JsValue MediaStreamTrackGetCapabilities(JsRealm realm, MediaStreamTrack self, JsObject wrapper) =>
        JsValue.Object(new JsObject(realm.ObjectPrototype));

    private static partial JsValue MediaStreamTrackGetConstraints(JsRealm realm, MediaStreamTrack self, JsObject wrapper) =>
        JsValue.Object(new JsObject(realm.ObjectPrototype));

    // Media Capture and Streams §4.3.8: the current value of each setting the
    // source supports. A canvas track reports the bitmap size, and the frame
    // rate when captureStream named one.
    private static partial JsValue MediaStreamTrackGetSettings(JsRealm realm, MediaStreamTrack self, JsObject wrapper)
    {
        var settings = new JsObject(realm.ObjectPrototype);
        if (self is CanvasCaptureMediaStreamTrack capture)
        {
            var (width, height) = CanvasElements.ContextOf(capture.Canvas) is CanvasContext2D context
                ? (context.BitmapWidth, context.BitmapHeight)
                : CanvasRenderingContext2D.SizeOf(capture.Canvas);
            settings.Set("width", JsValue.Number(width));
            settings.Set("height", JsValue.Number(height));
            if (capture.FrameRequestRate is { } rate)
            {
                settings.Set("frameRate", JsValue.Number(rate));
            }
        }
        else if (self is CameraMediaStreamTrack camera)
        {
            settings.Set("deviceId", JsValue.String(camera.ExposedDeviceId));
            if (camera.Device.Source.Frame is { } frame)
            {
                settings.Set("width", JsValue.Number(frame.Image.Width));
                settings.Set("height", JsValue.Number(frame.Image.Height));
            }
        }

        return JsValue.Object(settings);
    }

    // No source of these tracks has a constrainable property, so every
    // constraint set is satisfied by the current settings.
    private static partial JsValue MediaStreamTrackApplyConstraints(JsRealm realm, MediaStreamTrack self, JsValue[] args) =>
        FetchBinding.ResolvedPromise(realm, JsValue.Undefined);

    // MediaStream Image Capture §3.2: the promise settles at the track's next
    // frame when it has none yet, which a paint delivers on this realm's thread.
    private static partial JsValue ImageCaptureGrabFrame(JsRealm realm, ImageCapture self, JsObject wrapper)
    {
        var pixels = CanvasBindings.PixelsForRealm(realm);
        return FetchBinding.MakePromise(realm, (resolve, reject) => self.GrabFrame(
            pixels,
            bitmap => AbstractOperations.Call(realm.ActiveVm, resolve, JsValue.Undefined, [IdlInterfaces.Wrap(realm, bitmap)]),
            error => AbstractOperations.Call(realm.ActiveVm, reject, JsValue.Undefined, [DomExceptionBinding.Make(realm, error.Name, error.Message)])));
    }

    private static partial JsValue HTMLCanvasElementCaptureStream(JsRealm realm, Element self, JsObject wrapper, double? frameRequestRate) =>
        IdlInterfaces.Wrap(realm, CanvasCaptureMediaStreamTrack.Capture(self, frameRequestRate, CanvasBindings.PixelsForRealm(realm)));

    private static partial JsValue NavigatorMediaDevices(JsRealm realm, Starling.Js.Hosting.WindowNavigator self, JsObject wrapper) =>
        IdlInterfaces.Wrap(realm, MediaCaptureBinding.DevicesFor(realm));

    private static partial JsValue MediaDevicesEnumerateDevices(JsRealm realm, MediaDevices self, JsObject wrapper)
    {
        var items = new List<JsValue>();
        foreach (var device in self.EnumerateDevices())
        {
            items.Add(IdlInterfaces.Wrap(realm, device));
        }

        return FetchBinding.ResolvedPromise(realm, NodeBindings.MakeArray(realm, items));
    }

    // Media Capture and Streams §9.3: the only constraint these sources
    // recognize is deviceId.
    private static partial JsValue MediaDevicesGetSupportedConstraints(JsRealm realm, MediaDevices self, JsObject wrapper)
    {
        var supported = new JsObject(realm.ObjectPrototype);
        supported.Set("deviceId", JsValue.True);
        return JsValue.Object(supported);
    }

    // Media Capture and Streams §9.3 getUserMedia(): policy, then devices,
    // then the host's consent. The promise settles in a task on this
    // window's event loop.
    private static partial JsValue MediaDevicesGetUserMedia(JsRealm realm, MediaDevices self, JsValue[] args)
    {
        var constraints = IdlMarshal.ToDictionary(realm, IdlMarshal.Argument(args, 0), "MediaStreamConstraints");
        var audio = IdlMarshal.DictionaryMember(realm, constraints, "audio");
        var video = IdlMarshal.DictionaryMember(realm, constraints, "video");
        var audioRequested = audio.IsObject || JsValue.ToBoolean(audio);
        var videoRequested = video.IsObject || JsValue.ToBoolean(video);
        if (!audioRequested && !videoRequested)
        {
            throw new JsThrow(realm.NewTypeError("getUserMedia: neither audio nor video is requested."));
        }

        var document = WindowBinding.AssociatedDocument(realm);
        if ((audioRequested && !DocumentPermissionsPolicies.IsAllowedToUse(document, PolicyControlledFeature.Microphone))
            || (videoRequested && !DocumentPermissionsPolicies.IsAllowedToUse(document, PolicyControlledFeature.Camera)))
        {
            return Reject(realm, "NotAllowedError", "getUserMedia: the document is not allowed to use the device.");
        }

        var (deviceId, exact) = DeviceIdConstraint(realm, video);
        var camera = videoRequested ? self.SelectCamera(deviceId, exact) : null;
        if (audioRequested || camera is null)
        {
            return exact && deviceId is not null && !audioRequested
                ? Reject(realm, "OverconstrainedError", "getUserMedia: no camera has the requested deviceId.")
                : Reject(realm, "NotFoundError", "getUserMedia: the host offers no such device.");
        }

        var pixels = CanvasBindings.PixelsForRealm(realm);
        return FetchBinding.MakePromise(realm, (resolve, reject) =>
        {
            // Closing the devices when the document goes away cancels the prompt.
            var consent = self.RequestConsentAsync(camera, CancellationToken.None);
            consent.ContinueWith(task => WindowEventLoop.Post(realm, () =>
            {
                // A document that went away settles nothing.
                if (self.Closed)
                {
                    return;
                }

                if (!task.Result || self.OpenCamera(camera, pixels) is not { } stream)
                {
                    AbstractOperations.Call(realm.ActiveVm, reject, JsValue.Undefined, [DomExceptionBinding.Make(realm, "NotAllowedError", "getUserMedia: permission denied.")]);
                    return;
                }

                AbstractOperations.Call(realm.ActiveVm, resolve, JsValue.Undefined, [IdlInterfaces.Wrap(realm, stream)]);
            }), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        });
    }

    // The deviceId member of a MediaTrackConstraints: a string, or a
    // dictionary with exact or ideal. Only a string value is read.
    private static (string? DeviceId, bool Exact) DeviceIdConstraint(JsRealm realm, JsValue video)
    {
        if (!video.IsObject)
        {
            return (null, false);
        }

        var member = IdlMarshal.DictionaryMember(realm, video.AsObject, "deviceId");
        if (member.IsString)
        {
            return (member.AsString, false);
        }

        if (!member.IsObject)
        {
            return (null, false);
        }

        var exact = IdlMarshal.DictionaryMember(realm, member.AsObject, "exact");
        if (exact.IsString)
        {
            return (exact.AsString, true);
        }

        var ideal = IdlMarshal.DictionaryMember(realm, member.AsObject, "ideal");
        return ideal.IsString ? (ideal.AsString, false) : (null, false);
    }

    private static JsValue Reject(JsRealm realm, string name, string message) =>
        FetchBinding.RejectedPromise(realm, DomExceptionBinding.Make(realm, name, message));

    // Media Capture and Streams §9.2.1: the [Default] toJSON.
    private static partial JsValue MediaDeviceInfoToJSON(JsRealm realm, MediaDeviceInfo self, JsObject wrapper)
    {
        var json = new JsObject(realm.ObjectPrototype);
        json.Set("deviceId", JsValue.String(self.DeviceId));
        json.Set("kind", JsValue.String(self.Kind switch
        {
            MediaDeviceKind.Audioinput => "audioinput",
            MediaDeviceKind.Audiooutput => "audiooutput",
            _ => "videoinput",
        }));
        json.Set("label", JsValue.String(self.Label));
        json.Set("groupId", JsValue.String(self.GroupId));
        return JsValue.Object(json);
    }

    // Media Capture and Streams §9.2.2: empty before consent, otherwise the
    // ids, since no camera reports a range.
    private static partial JsValue InputDeviceInfoGetCapabilities(JsRealm realm, InputDeviceInfo self, JsObject wrapper)
    {
        var capabilities = new JsObject(realm.ObjectPrototype);
        if (self.DeviceId.Length > 0)
        {
            capabilities.Set("deviceId", JsValue.String(self.DeviceId));
            capabilities.Set("groupId", JsValue.String(self.GroupId));
        }

        return JsValue.Object(capabilities);
    }
}
