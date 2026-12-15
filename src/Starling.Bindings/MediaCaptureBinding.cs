// SPDX-License-Identifier: Apache-2.0
using Starling.Dom;
using Starling.Html.Canvas;
using Starling.Html.MediaCapture;
using Starling.Js.Runtime;
using MediaStreamTrack = Starling.Html.MediaCapture.MediaStreamTrack;

namespace Starling.Bindings;

/// <summary>Media Capture and Streams <c>MediaStream</c> and
/// <c>MediaStreamTrack</c>, and Media Capture from DOM Elements canvas capture.</summary>
internal static class MediaCaptureBinding
{
    /// <summary>Defines the interfaces in a window realm. Runs after the
    /// canvas bindings, which define <c>HTMLCanvasElement</c>.</summary>
    public static void Install(JsRealm realm)
    {
        MediaCaptureBindings.Install(realm);
        RegisterEventTarget<MediaStream>(realm);
        RegisterEventTarget<MediaStreamTrack>(realm);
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
}
