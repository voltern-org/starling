// SPDX-License-Identifier: Apache-2.0
using Starling.Common.Media;
using Starling.Dom;
using Starling.Dom.Media;
using Starling.Html;
using Starling.Js.Intrinsics;
using Starling.Js.Runtime;

namespace Starling.Bindings;

internal static partial class MediaBindings
{
    /// <summary>Binds the media interfaces. The wrappers of the track lists, text tracks and cues route script
    /// listeners to their objects, so the events that the media element fires reach them.</summary>
    internal static void InstallWithEventTargets(JsRealm realm)
    {
        IdlInterfaces.RegisterWrapper<AudioTrackList>(realm, (prototype, list) =>
        {
            var wrapper = AudioTrackListProperties.Wrap(realm, prototype, list);
            EventTargetBinding.BindWrapper(wrapper, list);
            return wrapper;
        });
        IdlInterfaces.RegisterWrapper<VideoTrackList>(realm, (prototype, list) =>
        {
            var wrapper = VideoTrackListProperties.Wrap(realm, prototype, list);
            EventTargetBinding.BindWrapper(wrapper, list);
            return wrapper;
        });
        IdlInterfaces.RegisterWrapper<TextTrackList>(realm, (prototype, list) =>
        {
            var wrapper = TextTrackListProperties.Wrap(realm, prototype, list);
            EventTargetBinding.BindWrapper(wrapper, list);
            return wrapper;
        });
        RegisterEventTarget<TextTrack>(realm);
        RegisterEventTarget<TextTrackCue>(realm);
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

    // HTML §4.8.11.15 TrackEvent. TrackEventInit.track is (VideoTrack or AudioTrack or TextTrack)?, so any
    // other object fails the union conversion.
    private static partial Func<TrackEvent> ConstructTrackEvent(JsRealm realm, JsValue[] args)
    {
        var (type, init) = EventsBindings.Arguments(realm, args, "TrackEvent", "TrackEventInit");
        var eventInit = init.EventInit();
        var member = init.Get("track");
        if (member.IsNullish)
        {
            return () => new TrackEvent(type, eventInit, (AudioTrack?)null);
        }

        if (IdlInterfaces.Unwrap<VideoTrack>(member) is { } video)
        {
            return () => new TrackEvent(type, eventInit, video);
        }

        if (IdlInterfaces.Unwrap<AudioTrack>(member) is { } audio)
        {
            return () => new TrackEvent(type, eventInit, audio);
        }

        var text = IdlInterfaces.Unwrap<TextTrack>(member)
            ?? throw new JsThrow(realm.NewTypeError("Failed to construct 'TrackEvent': track is not of type '(VideoTrack or AudioTrack or TextTrack)'."));
        return () => new TrackEvent(type, eventInit, text);
    }

    private static partial JsValue TrackEventTrack(JsRealm realm, TrackEvent self, JsObject wrapper)
        => IdlInterfaces.Wrap(realm, self.Track);

    // HTML §4.8.11.1 addTextTrack(): kind is a TextTrackKind, so an unknown string throws a TypeError.
    private static partial JsValue HTMLMediaElementAddTextTrack(JsRealm realm, Element self, JsValue[] args)
    {
        var kind = IdlMarshal.ToDomString(realm, args[0]) switch
        {
            "subtitles" => TextTrackKind.Subtitles,
            "captions" => TextTrackKind.Captions,
            "descriptions" => TextTrackKind.Descriptions,
            "chapters" => TextTrackKind.Chapters,
            "metadata" => TextTrackKind.Metadata,
            var other => throw new JsThrow(realm.NewTypeError($"Failed to execute 'addTextTrack' on 'HTMLMediaElement': The provided value '{other}' is not a valid enum value of type TextTrackKind.")),
        };
        var label = args.Length > 1 && !args[1].IsUndefined ? IdlMarshal.ToDomString(realm, args[1]) : "";
        var language = args.Length > 2 && !args[2].IsUndefined ? IdlMarshal.ToDomString(realm, args[2]) : "";
        return IdlInterfaces.Wrap(realm, HtmlMediaElements.AddTextTrack(self, kind, label, language));
    }

    // WebVTT §7.1 VTTCue(startTime, endTime, text).
    private static partial Func<VttCue> ConstructVTTCue(JsRealm realm, JsValue[] args)
    {
        IdlMarshal.RequireArguments(realm, args, 3, "VTTCue", "constructor");
        var startTime = IdlMarshal.ToDouble(realm, args[0]);
        var endTime = AbstractOperations.ToNumber(realm, args[1]);
        var text = IdlMarshal.ToDomString(realm, args[2]);
        return () => new VttCue(startTime, endTime, text);
    }

    // WebVTT §9.1 getCueAsHTML(): the cue text as a fragment of the realm's document.
    private static partial JsValue VTTCueGetCueAsHTML(JsRealm realm, VttCue self, JsObject wrapper)
        => IdlMarshal.Wrap<DocumentFragment>(realm, WebVttCueText.ToFragment(WebVttCueText.Parse(self.Text), WindowBinding.AssociatedDocument(realm)));

    private static partial JsValue GetVTTCueVertical(JsRealm realm, VttCue self, JsObject wrapper)
        => JsValue.String(self.Vertical switch
        {
            DirectionSetting.Rl => "rl",
            DirectionSetting.Lr => "lr",
            _ => "",
        });

    // Web IDL enumeration attributes ignore values outside the enumeration.
    private static partial void SetVTTCueVertical(JsRealm realm, VttCue self, JsObject wrapper, JsValue value)
    {
        switch (IdlMarshal.ToDomString(realm, value))
        {
            case "":
                self.Vertical = DirectionSetting.Horizontal;
                break;
            case "rl":
                self.Vertical = DirectionSetting.Rl;
                break;
            case "lr":
                self.Vertical = DirectionSetting.Lr;
                break;
        }
    }

    private static partial JsValue GetVTTCueLine(JsRealm realm, VttCue self, JsObject wrapper)
        => self.Line is { } line ? JsValue.Number(line) : JsValue.String("auto");

    private static partial void SetVTTCueLine(JsRealm realm, VttCue self, JsObject wrapper, JsValue value)
        => self.Line = LineAndPosition(realm, value, "line");

    private static partial JsValue GetVTTCuePosition(JsRealm realm, VttCue self, JsObject wrapper)
        => self.Position is { } position ? JsValue.Number(position) : JsValue.String("auto");

    private static partial void SetVTTCuePosition(JsRealm realm, VttCue self, JsObject wrapper, JsValue value)
        => self.Position = LineAndPosition(realm, value, "position");

    // Web IDL §3.2.24 (double or AutoKeyword): a number converts as a double; anything else must be "auto".
    private static double? LineAndPosition(JsRealm realm, JsValue value, string member)
    {
        if (value.IsNumber)
        {
            return IdlMarshal.ToDouble(realm, value);
        }

        var keyword = IdlMarshal.ToDomString(realm, value);
        return keyword == "auto"
            ? null
            : throw new JsThrow(realm.NewTypeError($"Failed to set the '{member}' property on 'VTTCue': The provided value '{keyword}' is not a valid enum value of type AutoKeyword."));
    }

    private static partial JsValue GetVTTCuePositionAlign(JsRealm realm, VttCue self, JsObject wrapper)
        => JsValue.String(self.PositionAlign switch
        {
            PositionAlignSetting.LineLeft => "line-left",
            PositionAlignSetting.Center => "center",
            PositionAlignSetting.LineRight => "line-right",
            _ => "auto",
        });

    private static partial void SetVTTCuePositionAlign(JsRealm realm, VttCue self, JsObject wrapper, JsValue value)
    {
        switch (IdlMarshal.ToDomString(realm, value))
        {
            case "line-left":
                self.PositionAlign = PositionAlignSetting.LineLeft;
                break;
            case "center":
                self.PositionAlign = PositionAlignSetting.Center;
                break;
            case "line-right":
                self.PositionAlign = PositionAlignSetting.LineRight;
                break;
            case "auto":
                self.PositionAlign = PositionAlignSetting.Auto;
                break;
        }
    }

    private static partial JsValue GetVTTRegionScroll(JsRealm realm, VttRegion self, JsObject wrapper)
        => JsValue.String(self.Scroll == ScrollSetting.Up ? "up" : "");

    private static partial void SetVTTRegionScroll(JsRealm realm, VttRegion self, JsObject wrapper, JsValue value)
    {
        switch (IdlMarshal.ToDomString(realm, value))
        {
            case "":
                self.Scroll = ScrollSetting.None;
                break;
            case "up":
                self.Scroll = ScrollSetting.Up;
                break;
        }
    }

    private static void RegisterEventTarget<T>(JsRealm realm) where T : Dom.Events.EventTarget =>
        IdlInterfaces.RegisterWrapper<T>(realm, (prototype, target) =>
        {
            var wrapper = new IdlInterfaces.PlatformObject(realm, prototype, target);
            EventTargetBinding.BindWrapper(wrapper, target);
            return wrapper;
        });

    private static string PlayRejection(string error) => error switch
    {
        "AbortError" => "The play() request was interrupted.",
        "NotSupportedError" => "The element has no supported source.",
        _ => "Playback is not allowed.",
    };
}
