// SPDX-License-Identifier: Apache-2.0
using Starling.Common.Media;
using Starling.Dom;
using Starling.Dom.Media;
using Starling.Js.Intrinsics;
using Starling.Js.Runtime;

namespace Starling.Bindings;

internal static partial class MediaBindings
{
    /// <summary>Binds the media interfaces. An <c>AudioTrackList</c> wrapper routes script listeners to its
    /// list, so the events that the media element fires at the list reach them.</summary>
    internal static void InstallWithEventTargets(JsRealm realm)
    {
        IdlInterfaces.RegisterWrapper<AudioTrackList>(realm, (prototype, list) =>
        {
            var wrapper = AudioTrackListProperties.Wrap(realm, prototype, list);
            EventTargetBinding.BindWrapper(wrapper, list);
            return wrapper;
        });
        Install(realm);
    }

    private static partial JsValue HTMLMediaElementCanPlayType(JsRealm realm, Element self, JsObject wrapper, string @type)
        => JsValue.String(MediaFormats.CanPlayType(@type));

    // HTML §4.8.11.8 play(): settles once playback starts, or rejects when it cannot.
    private static partial JsValue HTMLMediaElementPlay(JsRealm realm, Element self, JsObject wrapper)
    {
        var promise = new JsPromise(realm.PromisePrototype);
        HtmlMediaElements.Play(self, error =>
        {
            if (promise.State != PromiseState.Pending)
            {
                return;
            }

            if (error is null)
            {
                PromiseCtor.Resolve(realm, promise, JsValue.Undefined);
            }
            else
            {
                PromiseCtor.Reject(realm, promise, DomExceptionBinding.Make(realm, error, PlayRejection(error)));
            }
        });
        return JsValue.Object(promise);
    }

    // HTML §4.8.11.15 TrackEvent. TrackEventInit.track is (VideoTrack or AudioTrack or TextTrack)?, and only
    // AudioTrack exists, so any other object fails the union conversion.
    private static partial Func<TrackEvent> ConstructTrackEvent(JsRealm realm, JsValue[] args)
    {
        var (type, init) = EventsBindings.Arguments(realm, args, "TrackEvent", "TrackEventInit");
        var eventInit = init.EventInit();
        var member = init.Get("track");
        var track = member.IsNullish
            ? null
            : IdlInterfaces.Unwrap<AudioTrack>(member)
                ?? throw new JsThrow(realm.NewTypeError("Failed to construct 'TrackEvent': track is not of type '(VideoTrack or AudioTrack or TextTrack)'."));
        return () => new TrackEvent(type, eventInit, track);
    }

    private static partial JsValue TrackEventTrack(JsRealm realm, TrackEvent self, JsObject wrapper)
        => self.Track is { } track ? IdlInterfaces.Wrap(realm, track) : JsValue.Null;

    private static string PlayRejection(string error) => error switch
    {
        "AbortError" => "The play() request was interrupted.",
        "NotSupportedError" => "The element has no supported source.",
        _ => "Playback is not allowed.",
    };
}
