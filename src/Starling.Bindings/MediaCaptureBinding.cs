// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Common.Media;
using Starling.Dom;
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
    private static readonly ConditionalWeakTable<JsObject, StrongBox<JsValue>> DeviceArrays = [];

    // Media Capture and Streams §9.4: [SameObject] devices.
    internal static JsValue DevicesArray(JsRealm realm, DeviceChangeEvent ev, JsObject wrapper) =>
        DeviceArrays.GetValue(wrapper, _ => new StrongBox<JsValue>(
            IdlMarshal.FrozenArray(realm, ev.Devices.Select(device => IdlInterfaces.Wrap(realm, device)).ToArray()))).Value;

    /// <summary>Defines the interfaces in a window realm. Runs after the
    /// canvas bindings, which define <c>HTMLCanvasElement</c>.
    /// <paramref name="host"/> offers the window's cameras, or null for none.</summary>
    public static void Install(JsRealm realm, MediaCaptureHost? host)
    {
        Hosts.AddOrUpdate(realm, new StrongBox<MediaCaptureHost?>(host));
        MediaCaptureBindings.Install(realm);
        MediaConstraintsBinding.Install(realm);
        RegisterEventTarget<MediaStream>(realm);
        RegisterEventTarget<MediaStreamTrack>(realm);
        RegisterEventTarget<MediaDevices>(realm);
        MediaRecorderBindings.Install(realm);
        RegisterEventTarget<MediaRecorder>(realm);

        // The generator leaves event handler attributes to code. MediaDevices
        // exists only in a secure context.
        if (IdlInterfaces.IsSecureContext(realm))
        {
            EventTargetBinding.DefineEventHandlerAccessor(realm, IdlInterfaces.ExistingPrototype(realm, "MediaDevices"), "devicechange", reflectWindow: false);
        }

        var stream = IdlInterfaces.ExistingPrototype(realm, "MediaStream");
        EventTargetBinding.DefineEventHandlerAccessor(realm, stream, "addtrack", reflectWindow: false);
        EventTargetBinding.DefineEventHandlerAccessor(realm, stream, "removetrack", reflectWindow: false);

        var track = IdlInterfaces.ExistingPrototype(realm, "MediaStreamTrack");
        foreach (var type in (ReadOnlySpan<string>)["mute", "unmute", "ended"])
        {
            EventTargetBinding.DefineEventHandlerAccessor(realm, track, type, reflectWindow: false);
        }
    }

    /// <summary>The <c>MediaDevices</c> of the realm's window, one per realm.</summary>
    internal static MediaDevices DevicesFor(JsRealm realm) => Devices.GetValue(realm, static realm =>
    {
        var document = WindowBinding.AssociatedDocument(realm);
        var host = Hosts.TryGetValue(realm, out var box) ? box.Value : null;
        return new MediaDevices(host, document, WindowProxies.OriginOf(realm).Serialize(),
            feature => DocumentPermissionsPolicies.IsAllowedToUse(document, PolicyControlledFeatures.FromToken(feature)),
            task => WindowEventLoop.Post(realm, task));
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

    private static partial Func<MediaStreamTrackEvent> ConstructMediaStreamTrackEvent(JsRealm realm, JsValue[] args)
    {
        IdlMarshal.RequireArguments(realm, args, 2, "MediaStreamTrackEvent", "constructor");
        var type = IdlMarshal.ToDomString(realm, args[0]);
        var init = IdlMarshal.ToDictionary(realm, args[1], "MediaStreamTrackEventInit");
        var eventInit = EventTargetBinding.ReadInit(init is null ? JsValue.Undefined : JsValue.Object(init));
        var track = IdlMarshal.ToInterface<MediaStreamTrack>(realm, IdlMarshal.DictionaryMember(realm, init, "track"), "MediaStreamTrack");
        return () => new MediaStreamTrackEvent(type, track, eventInit);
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

    // Media Capture and Streams §4.3.8: a device source has one settings
    // dictionary, so each capability is that setting. A canvas source reports
    // none, since its size follows the page.
    private static partial JsValue MediaStreamTrackGetCapabilities(JsRealm realm, MediaStreamTrack self, JsObject wrapper) =>
        self is CanvasCaptureMediaStreamTrack
            ? JsValue.Object(new JsObject(realm.ObjectPrototype))
            : MediaConstraintsBinding.FromCapabilities(realm, self.Settings);

    private static partial JsValue MediaStreamTrackGetConstraints(JsRealm realm, MediaStreamTrack self, JsObject wrapper) =>
        MediaConstraintsBinding.FromConstraints(realm, self.Constraints);

    private static partial JsValue MediaStreamTrackGetSettings(JsRealm realm, MediaStreamTrack self, JsObject wrapper) =>
        MediaConstraintsBinding.FromSettings(realm, self.Settings);

    // Media Capture and Streams §4.3.1 applyConstraints(): the promise settles
    // in a task. A failed constraint rejects with OverconstrainedError and
    // keeps the current constraints.
    private static partial JsValue MediaStreamTrackApplyConstraints(JsRealm realm, MediaStreamTrack self, JsValue[] args)
    {
        MediaTrackConstraints constraints;
        try
        {
            constraints = MediaConstraintsBinding.ToConstraints(realm, IdlMarshal.Argument(args, 0));
        }
        catch (JsThrow thrown)
        {
            return FetchBinding.RejectedPromise(realm, thrown.Value);
        }

        return FetchBinding.MakePromise(realm, (resolve, reject) => WindowEventLoop.Post(realm, () =>
        {
            if (self.ApplyConstraints(constraints) is { } failed)
            {
                AbstractOperations.Call(realm.ActiveVm, reject, JsValue.Undefined,
                    [MediaConstraintsBinding.MakeError(realm, failed, "applyConstraints: the source cannot satisfy the constraints.")]);
                return;
            }

            AbstractOperations.Call(realm.ActiveVm, resolve, JsValue.Undefined, [JsValue.Undefined]);
        }));
    }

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

    private static partial JsValue HTMLMediaElementCaptureStream(JsRealm realm, Element self, JsObject wrapper) =>
        IdlInterfaces.Wrap(realm, MediaStreamElements.Capture(self, CanvasBindings.PixelsForRealm(realm)));

    private static partial JsValue NavigatorMediaDevices(JsRealm realm, Starling.Js.Hosting.WindowNavigator self, JsObject wrapper) =>
        IdlInterfaces.Wrap(realm, MediaCaptureBinding.DevicesFor(realm));

    private static partial JsValue MediaDevicesEnumerateDevices(JsRealm realm, MediaDevices self, JsObject wrapper)
    {
        return FetchBinding.MakePromise(realm, (resolve, _) => self.WhenVisible(() =>
        {
            var items = new List<JsValue>();
            foreach (var device in self.EnumerateDevices())
            {
                items.Add(IdlInterfaces.Wrap(realm, device));
            }

            AbstractOperations.Call(realm.ActiveVm, resolve, JsValue.Undefined, [NodeBindings.MakeArray(realm, items)]);
        }));
    }

    // Media Capture and Streams §9.3: the constrainable properties Starling applies.
    private static partial JsValue MediaDevicesGetSupportedConstraints(JsRealm realm, MediaDevices self, JsObject wrapper)
    {
        var supported = new JsObject(realm.ObjectPrototype);
        foreach (var name in MediaConstraintSelection.SupportedNames)
        {
            supported.Set(name, JsValue.True);
        }

        return JsValue.Object(supported);
    }

    // Media Capture and Streams §9.3 getUserMedia(): policy, then devices,
    // then the host's consent. The promise settles in a task on this
    // window's event loop.
    private static partial JsValue MediaDevicesGetUserMedia(JsRealm realm, MediaDevices self, JsValue[] args)
    {
        var constraints = IdlMarshal.ToDictionary(realm, IdlMarshal.Argument(args, 0), "MediaStreamConstraints");
        var audio = IdlMarshal.DictionaryMember(realm, constraints, "audio");
        var audioConstraints = audio.IsObject ? MediaConstraintsBinding.ToConstraints(realm, audio) : MediaTrackConstraints.None;
        var video = IdlMarshal.DictionaryMember(realm, constraints, "video");
        var videoConstraints = video.IsObject ? MediaConstraintsBinding.ToConstraints(realm, video) : MediaTrackConstraints.None;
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

        if (document.Hidden)
        {
            return FetchBinding.MakePromise(realm, (resolve, _) => self.WhenVisible(() =>
                AbstractOperations.Call(realm.ActiveVm, resolve, JsValue.Undefined,
                    [SelectDevices(realm, self, audioRequested ? audioConstraints : null, videoRequested ? videoConstraints : null)])));
        }

        return SelectDevices(realm, self, audioRequested ? audioConstraints : null, videoRequested ? videoConstraints : null);
    }

    private static JsValue SelectDevices(JsRealm realm, MediaDevices self, MediaTrackConstraints? audioConstraints, MediaTrackConstraints? videoConstraints)
    {
        // Each requested kind needs a device. Devices that all fail a required
        // constraint make the request overconstrained.
        var microphoneSelection = audioConstraints is null ? null : self.SelectMicrophone(audioConstraints);
        var cameraSelection = videoConstraints is null ? null : self.SelectCamera(videoConstraints);
        if (microphoneSelection is DeviceSelection<AudioInputDevice>.NoDevice || cameraSelection is DeviceSelection<VideoInputDevice>.NoDevice)
        {
            return Reject(realm, "NotFoundError", "getUserMedia: the host offers no such device.");
        }

        if (((microphoneSelection as DeviceSelection<AudioInputDevice>.Overconstrained)?.Constraint
            ?? (cameraSelection as DeviceSelection<VideoInputDevice>.Overconstrained)?.Constraint) is { } failed)
        {
            return FetchBinding.RejectedPromise(realm,
                MediaConstraintsBinding.MakeError(realm, failed, "getUserMedia: no device satisfies the constraints."));
        }

        var microphone = (microphoneSelection as DeviceSelection<AudioInputDevice>.Found)?.Device;
        var camera = (cameraSelection as DeviceSelection<VideoInputDevice>.Found)?.Device;
        var pixels = CanvasBindings.PixelsForRealm(realm);
        return FetchBinding.MakePromise(realm, (resolve, reject) =>
        {
            // Closing the devices when the document goes away cancels the prompt.
            var consent = self.RequestConsentAsync(camera, microphone, CancellationToken.None);
            consent.ContinueWith(task => WindowEventLoop.Post(realm, () =>
            {
                // A document that went away settles nothing.
                if (self.Closed)
                {
                    return;
                }

                if (!task.Result)
                {
                    AbstractOperations.Call(realm.ActiveVm, reject, JsValue.Undefined, [DomExceptionBinding.Make(realm, "NotAllowedError", "getUserMedia: permission denied.")]);
                    return;
                }

                self.WhenFocused(() =>
                {
                    var cameraRequest = camera is null ? null : new DeviceRequest<VideoInputDevice>(camera, videoConstraints!);
                    var microphoneRequest = microphone is null ? null : new DeviceRequest<AudioInputDevice>(microphone, audioConstraints!);
                    if (self.Open(cameraRequest, microphoneRequest, pixels) is { } stream)
                    {
                        AbstractOperations.Call(realm.ActiveVm, resolve, JsValue.Undefined, [IdlInterfaces.Wrap(realm, stream)]);
                    }
                });
            }), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        });
    }

    private static partial Func<DeviceChangeEvent> ConstructDeviceChangeEvent(JsRealm realm, JsValue[] args)
    {
        IdlMarshal.RequireArguments(realm, args, 1, "DeviceChangeEvent", "constructor");
        var type = IdlMarshal.ToDomString(realm, args[0]);
        var init = IdlMarshal.ToDictionary(realm, IdlMarshal.Argument(args, 1), "DeviceChangeEventInit");
        var eventInit = EventTargetBinding.ReadInit(init is null ? JsValue.Undefined : JsValue.Object(init));
        var list = IdlMarshal.DictionaryMember(realm, init, "devices");
        IReadOnlyList<MediaDeviceInfo> devices = list.IsUndefined
            ? []
            : IdlMarshal.ToSequence(realm, list, item => IdlMarshal.ToInterface<MediaDeviceInfo>(realm, item, "MediaDeviceInfo"));
        return () => new DeviceChangeEvent(type, devices, eventInit);
    }

    private static partial JsValue DeviceChangeEventDevices(JsRealm realm, DeviceChangeEvent self, JsObject wrapper) =>
        MediaCaptureBinding.DevicesArray(realm, self, wrapper);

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
    // device's capabilities.
    private static partial JsValue InputDeviceInfoGetCapabilities(JsRealm realm, InputDeviceInfo self, JsObject wrapper) =>
        self.Settings is { } settings
            ? MediaConstraintsBinding.FromCapabilities(realm, settings)
            : JsValue.Object(new JsObject(realm.ObjectPrototype));

    private static partial JsValue GetHTMLMediaElementSrcObject(JsRealm realm, Element self, JsObject wrapper) =>
        MediaStreamElements.SrcObjectOf(self) is { } provider ? IdlInterfaces.Wrap(realm, provider) : JsValue.Null;

    // HTML §4.8.11.2: MediaProvider? is (MediaStream or MediaSource or Blob), and Media Source Extensions §10.3 adds
    // MediaSourceHandle.
    private static partial void SetHTMLMediaElementSrcObject(JsRealm realm, Element self, JsObject wrapper, JsValue value)
    {
        object? provider = value.IsNullish
            ? null
            : IdlInterfaces.Unwrap<MediaStream>(value) as object
                ?? MediaSourceBindings.ToMediaProvider(value)
                ?? IdlInterfaces.Unwrap<Net.WebBlob>(value)
                ?? throw new JsThrow(realm.NewTypeError("The value is not of type '(MediaStream or MediaSource or MediaSourceHandle or Blob)'."));
        switch (provider)
        {
            case Dom.Media.MediaSource source:
                HtmlMediaElements.SetMediaSourceObject(self, source);
                break;
            case Dom.Media.MediaSourceHandle handle:
                HtmlMediaElements.SetMediaSourceObject(self, handle, task => WindowEventLoop.TryPost(realm, task));
                break;
            case Net.WebBlob blob:
                HtmlMediaElements.SetBlob(self, new(blob, blob.Bytes));
                break;
            default:
                MediaStreamElements.SetSrcObject(self, (MediaStream?)provider);
                break;
        }
    }
}
