// SPDX-License-Identifier: Apache-2.0
using System.Globalization;
using Starling.Css.WebAnimations;
using Starling.Dom;
using Starling.Dom.Events;
using Starling.Js.Hosting;
using Starling.Js.Runtime;

namespace Starling.Bindings;

/// <summary>
/// Constructors and script-value members of the generated event interfaces.
/// Each constructor converts its init dictionary as Web IDL §3.2.17 requires:
/// inherited dictionaries first, then each dictionary's members in
/// lexicographical order, every member converted to its IDL type.
/// </summary>
internal static partial class EventsBindings
{
    private static partial Func<AnimationEvent> ConstructAnimationEvent(JsRealm realm, JsValue[] args)
    {
        var (type, init) = Arguments(realm, args, "AnimationEvent", "AnimationEventInit");
        var eventInit = init.EventInit();
        var animation = IdlMarshal.ToNullableInterface<CssAnimation>(realm, init.Get("animation"), "CSSAnimation");
        var animationName = init.String("animationName");
        var elapsedTime = init.Double("elapsedTime");
        var pseudoElement = init.String("pseudoElement");
        return () => new AnimationEvent(type, eventInit)
        {
            Animation = animation,
            AnimationName = animationName,
            ElapsedTime = elapsedTime,
            PseudoElement = pseudoElement,
        };
    }

    private static partial Func<TransitionEvent> ConstructTransitionEvent(JsRealm realm, JsValue[] args)
    {
        var (type, init) = Arguments(realm, args, "TransitionEvent", "TransitionEventInit");
        var eventInit = init.EventInit();
        var animation = IdlMarshal.ToNullableInterface<CssTransition>(realm, init.Get("animation"), "CSSTransition");
        var elapsedTime = init.Double("elapsedTime");
        var propertyName = init.String("propertyName");
        var pseudoElement = init.String("pseudoElement");
        return () => new TransitionEvent(type, eventInit)
        {
            Animation = animation,
            PropertyName = propertyName,
            ElapsedTime = elapsedTime,
            PseudoElement = pseudoElement,
        };
    }

    // ---- UI Events -------------------------------------------------------------

    private static partial Func<UiEvent> ConstructUIEvent(JsRealm realm, JsValue[] args)
    {
        var (type, init) = Arguments(realm, args, "UIEvent", "UIEventInit");
        var eventInit = init.EventInit();
        var ui = init.UiEventInit();
        return () => new UiEvent(type, eventInit) { Detail = ui.Detail, View = ui.View, Which = ui.Which };
    }

    private static partial JsValue UIEventView(JsRealm realm, UiEvent self, JsObject wrapper) =>
        self.View is { } view ? JsValue.Object(DomWrappers.Wrap(realm, view)) : JsValue.Null;

    private static partial JsValue UIEventInitUIEvent(JsRealm realm, UiEvent self, JsValue[] args)
    {
        var legacy = new LegacyArguments(realm, args, "UIEvent", "initUIEvent");
        var type = legacy.String(0);
        var bubbles = legacy.Boolean(1);
        var cancelable = legacy.Boolean(2);
        var view = legacy.Window(3);
        var detail = legacy.Long(4);
        self.InitUiEvent(type, bubbles, cancelable, view, detail);
        return JsValue.Undefined;
    }

    // UI Events: the data argument defaults to the string "undefined".
    private static partial JsValue TextEventInitTextEvent(JsRealm realm, TextEvent self, JsValue[] args)
    {
        var legacy = new LegacyArguments(realm, args, "TextEvent", "initTextEvent");
        var type = legacy.String(0);
        var bubbles = legacy.Boolean(1);
        var cancelable = legacy.Boolean(2);
        var view = legacy.Window(3);
        var data = args.Length > 4 && !args[4].IsUndefined ? IdlMarshal.ToDomString(realm, args[4]) : "undefined";
        self.InitTextEvent(type, bubbles, cancelable, view, data);
        return JsValue.Undefined;
    }

    private static partial Func<MouseEvent> ConstructMouseEvent(JsRealm realm, JsValue[] args)
    {
        var (type, init) = Arguments(realm, args, "MouseEvent", "MouseEventInit");
        var eventInit = init.EventInit();
        var ui = init.UiEventInit();
        var modifiers = init.Modifiers();
        var mouse = init.MouseEventInit();
        return () => new MouseEvent(type, eventInit)
        {
            Detail = ui.Detail,
            View = ui.View,
            Which = ui.Which,
            Modifiers = modifiers,
            Button = mouse.Button,
            Buttons = mouse.Buttons,
            ClientX = mouse.ClientX,
            ClientY = mouse.ClientY,
            RelatedTarget = mouse.RelatedTarget,
            ScreenX = mouse.ScreenX,
            ScreenY = mouse.ScreenY,
            MovementX = mouse.MovementX,
            MovementY = mouse.MovementY,
        };
    }

    private static partial JsValue MouseEventInitMouseEvent(JsRealm realm, MouseEvent self, JsValue[] args)
    {
        var legacy = new LegacyArguments(realm, args, "MouseEvent", "initMouseEvent");
        var type = legacy.String(0);
        var bubbles = legacy.Boolean(1);
        var cancelable = legacy.Boolean(2);
        var view = legacy.Window(3);
        var detail = legacy.Long(4);
        var screenX = legacy.Long(5);
        var screenY = legacy.Long(6);
        var clientX = legacy.Long(7);
        var clientY = legacy.Long(8);
        var ctrlKey = legacy.Boolean(9);
        var altKey = legacy.Boolean(10);
        var shiftKey = legacy.Boolean(11);
        var metaKey = legacy.Boolean(12);
        var button = unchecked((short)legacy.Long(13));
        var relatedTarget = legacy.EventTarget(14);
        self.InitMouseEvent(type, bubbles, cancelable, view, detail, screenX, screenY, clientX, clientY,
            ctrlKey, altKey, shiftKey, metaKey, button, relatedTarget);
        return JsValue.Undefined;
    }

    // CSSOM View §12: pageX adds the scroll position of the event's window.
    private static partial JsValue MouseEventPageX(JsRealm realm, MouseEvent self, JsObject wrapper) =>
        JsValue.Number(self.ClientX + WindowBinding.ScrollOffset(realm).X);

    private static partial JsValue MouseEventPageY(JsRealm realm, MouseEvent self, JsObject wrapper) =>
        JsValue.Number(self.ClientY + WindowBinding.ScrollOffset(realm).Y);

    // CSSOM View §10: while the event is dispatched, offsetX is relative to
    // the padding edge of the target, in its own untransformed space.
    // Otherwise it is pageX.
    private static partial JsValue MouseEventOffsetX(JsRealm realm, MouseEvent self, JsObject wrapper) =>
        PaddingOffset(realm, self) is { } offset ? JsValue.Number(offset.X) : MouseEventPageX(realm, self, wrapper);

    private static partial JsValue MouseEventOffsetY(JsRealm realm, MouseEvent self, JsObject wrapper) =>
        PaddingOffset(realm, self) is { } offset ? JsValue.Number(offset.Y) : MouseEventPageY(realm, self, wrapper);

    private static (double X, double Y)? PaddingOffset(JsRealm realm, MouseEvent self)
    {
        if (!self.IsBeingDispatched || self.Target is not Element target || WindowBinding.LayoutHostForRealm(realm) is not { } host
            || !host.TryMapToBox(target, self.ClientX, self.ClientY, out var x, out var y))
        {
            return null;
        }

        return (x - Pixels(host.GetComputedProperty(target, "border-left-width")),
            y - Pixels(host.GetComputedProperty(target, "border-top-width")));

        static double Pixels(string value) =>
            value.EndsWith("px", StringComparison.Ordinal)
            && double.TryParse(value.AsSpan(0, value.Length - 2), NumberStyles.Float, CultureInfo.InvariantCulture, out var px)
                ? px
                : 0;
    }

    private static partial Func<PointerEvent> ConstructPointerEvent(JsRealm realm, JsValue[] args)
    {
        var (type, init) = Arguments(realm, args, "PointerEvent", "PointerEventInit");
        var eventInit = init.EventInit();
        var ui = init.UiEventInit();
        var modifiers = init.Modifiers();
        var mouse = init.MouseEventInit();
        var altitudeAngle = init.OptionalDouble("altitudeAngle");
        var azimuthAngle = init.OptionalDouble("azimuthAngle");
        var coalescedEvents = init.Sequence("coalescedEvents", value => IdlMarshal.ToInterface<PointerEvent>(realm, value, "PointerEvent"));
        var height = init.Double("height", 1);
        var isPrimary = init.Boolean("isPrimary");
        var persistentDeviceId = init.Long("persistentDeviceId");
        var pointerId = init.Long("pointerId");
        var pointerType = init.String("pointerType");
        var predictedEvents = init.Sequence("predictedEvents", value => IdlMarshal.ToInterface<PointerEvent>(realm, value, "PointerEvent"));
        var pressure = init.Float("pressure");
        var tangentialPressure = init.Float("tangentialPressure");
        var tiltX = init.OptionalLong("tiltX");
        var tiltY = init.OptionalLong("tiltY");
        var twist = init.Long("twist");
        var width = init.Double("width", 1);
        return () => new PointerEvent(type, eventInit)
        {
            Detail = ui.Detail,
            View = ui.View,
            Which = ui.Which,
            Modifiers = modifiers,
            Button = mouse.Button,
            Buttons = mouse.Buttons,
            ClientX = mouse.ClientX,
            ClientY = mouse.ClientY,
            RelatedTarget = mouse.RelatedTarget,
            ScreenX = mouse.ScreenX,
            ScreenY = mouse.ScreenY,
            MovementX = mouse.MovementX,
            MovementY = mouse.MovementY,
            Orientation = PointerOrientation.From(tiltX, tiltY, altitudeAngle, azimuthAngle),
            CoalescedEvents = coalescedEvents,
            Height = height,
            IsPrimary = isPrimary,
            PersistentDeviceId = persistentDeviceId,
            PointerId = pointerId,
            PointerType = pointerType,
            PredictedEvents = predictedEvents,
            Pressure = pressure,
            TangentialPressure = tangentialPressure,
            Twist = twist,
            Width = width,
        };
    }

    private static partial JsValue PointerEventGetCoalescedEvents(JsRealm realm, PointerEvent self, JsObject wrapper) =>
        EventArray(realm, self.GetCoalescedEvents());

    private static partial JsValue PointerEventGetPredictedEvents(JsRealm realm, PointerEvent self, JsObject wrapper) =>
        EventArray(realm, self.GetPredictedEvents());

    private static JsValue EventArray(JsRealm realm, IReadOnlyList<PointerEvent> events)
    {
        var items = new JsValue[events.Count];
        for (var i = 0; i < items.Length; i++)
        {
            items[i] = IdlInterfaces.Wrap(realm, events[i]);
        }

        return JsValue.Object(new JsArray(realm, items));
    }

    private static partial Func<WheelEvent> ConstructWheelEvent(JsRealm realm, JsValue[] args)
    {
        var (type, init) = Arguments(realm, args, "WheelEvent", "WheelEventInit");
        var eventInit = init.EventInit();
        var ui = init.UiEventInit();
        var modifiers = init.Modifiers();
        var mouse = init.MouseEventInit();
        var deltaMode = init.UnsignedLong("deltaMode");
        var deltaX = init.Double("deltaX");
        var deltaY = init.Double("deltaY");
        var deltaZ = init.Double("deltaZ");
        return () => new WheelEvent(type, eventInit)
        {
            Detail = ui.Detail,
            View = ui.View,
            Which = ui.Which,
            Modifiers = modifiers,
            Button = mouse.Button,
            Buttons = mouse.Buttons,
            ClientX = mouse.ClientX,
            ClientY = mouse.ClientY,
            RelatedTarget = mouse.RelatedTarget,
            ScreenX = mouse.ScreenX,
            ScreenY = mouse.ScreenY,
            MovementX = mouse.MovementX,
            MovementY = mouse.MovementY,
            DeltaMode = deltaMode,
            DeltaX = deltaX,
            DeltaY = deltaY,
            DeltaZ = deltaZ,
        };
    }

    private static partial Func<KeyboardEvent> ConstructKeyboardEvent(JsRealm realm, JsValue[] args)
    {
        var (type, init) = Arguments(realm, args, "KeyboardEvent", "KeyboardEventInit");
        var eventInit = init.EventInit();
        var ui = init.UiEventInit();
        var modifiers = init.Modifiers();
        var charCode = init.UnsignedLong("charCode");
        var code = init.String("code");
        var isComposing = init.Boolean("isComposing");
        var key = init.String("key");
        var keyCode = init.UnsignedLong("keyCode");
        var location = init.UnsignedLong("location");
        var repeat = init.Boolean("repeat");
        return () => new KeyboardEvent(type, eventInit)
        {
            Detail = ui.Detail,
            View = ui.View,
            Which = ui.Which,
            Modifiers = modifiers,
            CharCode = charCode,
            Code = code,
            IsComposing = isComposing,
            Key = key,
            KeyCode = keyCode,
            Location = location,
            Repeat = repeat,
        };
    }

    private static partial JsValue KeyboardEventInitKeyboardEvent(JsRealm realm, KeyboardEvent self, JsValue[] args)
    {
        var legacy = new LegacyArguments(realm, args, "KeyboardEvent", "initKeyboardEvent");
        var type = legacy.String(0);
        var bubbles = legacy.Boolean(1);
        var cancelable = legacy.Boolean(2);
        var view = legacy.Window(3);
        var key = legacy.String(4);
        var location = legacy.UnsignedLong(5);
        var ctrlKey = legacy.Boolean(6);
        var altKey = legacy.Boolean(7);
        var shiftKey = legacy.Boolean(8);
        var metaKey = legacy.Boolean(9);
        self.InitKeyboardEvent(type, bubbles, cancelable, view, key, location, ctrlKey, altKey, shiftKey, metaKey);
        return JsValue.Undefined;
    }

    private static partial Func<InputEvent> ConstructInputEvent(JsRealm realm, JsValue[] args)
    {
        var (type, init) = Arguments(realm, args, "InputEvent", "InputEventInit");
        var eventInit = init.EventInit();
        var ui = init.UiEventInit();
        var data = init.NullableString("data");
        var inputType = init.String("inputType");
        var isComposing = init.Boolean("isComposing");
        var targetRanges = init.Sequence("targetRanges", item => IdlMarshal.ToInterface<StaticRange>(realm, item, "StaticRange"));
        var transfer = init.Get("dataTransfer");
        var dataTransfer = transfer.IsNullish ? null : IdlMarshal.ToInterface<DataTransfer>(realm, transfer, "DataTransfer");
        return () => new InputEvent(type, eventInit)
        {
            Detail = ui.Detail,
            View = ui.View,
            Which = ui.Which,
            Data = data,
            InputType = inputType,
            IsComposing = isComposing,
            TargetRanges = targetRanges,
            DataTransfer = dataTransfer,
        };
    }

    private static partial JsValue InputEventGetTargetRanges(JsRealm realm, InputEvent self, JsObject wrapper) =>
        NodeBindings.MakeArray(realm, [.. self.GetTargetRanges().Select(range => IdlInterfaces.Wrap(realm, range))]);

    private static partial Func<FocusEvent> ConstructFocusEvent(JsRealm realm, JsValue[] args)
    {
        var (type, init) = Arguments(realm, args, "FocusEvent", "FocusEventInit");
        var eventInit = init.EventInit();
        var ui = init.UiEventInit();
        var relatedTarget = init.EventTarget("relatedTarget");
        return () => new FocusEvent(type, eventInit)
        {
            Detail = ui.Detail,
            View = ui.View,
            Which = ui.Which,
            RelatedTarget = relatedTarget,
        };
    }

    private static partial Func<CompositionEvent> ConstructCompositionEvent(JsRealm realm, JsValue[] args)
    {
        var (type, init) = Arguments(realm, args, "CompositionEvent", "CompositionEventInit");
        var eventInit = init.EventInit();
        var ui = init.UiEventInit();
        var data = init.String("data");
        return () => new CompositionEvent(type, eventInit)
        {
            Detail = ui.Detail,
            View = ui.View,
            Which = ui.Which,
            Data = data,
        };
    }

    private static partial JsValue CompositionEventInitCompositionEvent(JsRealm realm, CompositionEvent self, JsValue[] args)
    {
        var legacy = new LegacyArguments(realm, args, "CompositionEvent", "initCompositionEvent");
        var type = legacy.String(0);
        var bubbles = legacy.Boolean(1);
        var cancelable = legacy.Boolean(2);
        var view = legacy.Window(3);
        var data = legacy.String(4);
        self.InitCompositionEvent(type, bubbles, cancelable, view, data);
        return JsValue.Undefined;
    }

    // ---- Touch Events ----------------------------------------------------------

    private static partial Func<Touch> ConstructTouch(JsRealm realm, JsValue[] args)
    {
        IdlMarshal.RequireArguments(realm, args, 1, "Touch", "constructor");
        var init = new InitReader(realm, IdlMarshal.Argument(args, 0), "TouchInit");
        var altitudeAngle = init.Double("altitudeAngle");
        var azimuthAngle = init.Double("azimuthAngle");
        var clientX = init.Double("clientX");
        var clientY = init.Double("clientY");
        var force = init.Float("force");
        var identifier = init.RequiredLong("identifier");
        var pageX = init.Double("pageX");
        var pageY = init.Double("pageY");
        var radiusX = init.Float("radiusX");
        var radiusY = init.Float("radiusY");
        var rotationAngle = init.Float("rotationAngle");
        var screenX = init.Double("screenX");
        var screenY = init.Double("screenY");
        var target = init.RequiredEventTarget("target");
        var touchType = init.TouchType("touchType");
        return () => new Touch(identifier, target)
        {
            AltitudeAngle = (float)altitudeAngle,
            AzimuthAngle = (float)azimuthAngle,
            ClientX = clientX,
            ClientY = clientY,
            Force = force,
            PageX = pageX,
            PageY = pageY,
            RadiusX = radiusX,
            RadiusY = radiusY,
            RotationAngle = rotationAngle,
            ScreenX = screenX,
            ScreenY = screenY,
            TouchType = touchType,
        };
    }

    private static partial Func<TouchEvent> ConstructTouchEvent(JsRealm realm, JsValue[] args)
    {
        var (type, init) = Arguments(realm, args, "TouchEvent", "TouchEventInit");
        var eventInit = init.EventInit();
        var ui = init.UiEventInit();
        var modifiers = init.Modifiers();
        Touch ToTouch(JsValue value) => IdlMarshal.ToInterface<Touch>(realm, value, "Touch");
        var changedTouches = init.Sequence("changedTouches", ToTouch);
        var targetTouches = init.Sequence("targetTouches", ToTouch);
        var touches = init.Sequence("touches", ToTouch);
        return () => new TouchEvent(type, eventInit)
        {
            Detail = ui.Detail,
            View = ui.View,
            Which = ui.Which,
            Modifiers = modifiers,
            ChangedTouches = new TouchList(changedTouches),
            TargetTouches = new TouchList(targetTouches),
            Touches = new TouchList(touches),
        };
    }

    // ---- HTML ------------------------------------------------------------------

    private static partial Func<PopStateEvent> ConstructPopStateEvent(JsRealm realm, JsValue[] args)
    {
        var (type, init) = Arguments(realm, args, "PopStateEvent", "PopStateEventInit");
        var eventInit = init.EventInit();
        var hasUAVisualTransition = init.Boolean("hasUAVisualTransition");
        var state = init.Any("state", JsValue.Null);
        return () => new PopStateEvent(type, eventInit) { HasUAVisualTransition = hasUAVisualTransition, State = state };
    }

    private static partial JsValue PopStateEventState(JsRealm realm, PopStateEvent self, JsObject wrapper) =>
        self.State is JsValue state ? state : JsValue.Null;

    private static partial Func<HashChangeEvent> ConstructHashChangeEvent(JsRealm realm, JsValue[] args)
    {
        var (type, init) = Arguments(realm, args, "HashChangeEvent", "HashChangeEventInit");
        var eventInit = init.EventInit();
        var newUrl = init.UsvString("newURL");
        var oldUrl = init.UsvString("oldURL");
        return () => new HashChangeEvent(type, eventInit) { NewURL = newUrl, OldURL = oldUrl };
    }

    private static partial JsValue SecurityPolicyViolationEventDisposition(JsRealm realm, SecurityPolicyViolationEvent self, JsObject wrapper) =>
        JsValue.String(self.Disposition == ViolationDisposition.Report ? "report" : "enforce");

    private static partial Func<SecurityPolicyViolationEvent> ConstructSecurityPolicyViolationEvent(JsRealm realm, JsValue[] args)
    {
        var (type, init) = Arguments(realm, args, "SecurityPolicyViolationEvent", "SecurityPolicyViolationEventInit");
        var eventInit = init.EventInit();
        var blockedUri = init.UsvString("blockedURI");
        var columnNumber = (uint)init.UnsignedLong("columnNumber");
        var disposition = init.String("disposition") switch
        {
            "" or "enforce" => ViolationDisposition.Enforce,
            "report" => ViolationDisposition.Report,
            var other => throw new JsThrow(realm.NewTypeError($"'{other}' is not a valid SecurityPolicyViolationEventDisposition.")),
        };
        var documentUri = init.UsvString("documentURI");
        var effectiveDirective = init.String("effectiveDirective");
        var lineNumber = (uint)init.UnsignedLong("lineNumber");
        var originalPolicy = init.String("originalPolicy");
        var referrer = init.UsvString("referrer");
        var sample = init.String("sample");
        var sourceFile = init.UsvString("sourceFile");
        var statusCode = unchecked((ushort)init.UnsignedLong("statusCode"));
        var violatedDirective = init.String("violatedDirective");
        return () => new SecurityPolicyViolationEvent(type, eventInit)
        {
            BlockedURI = blockedUri,
            ColumnNumber = columnNumber,
            Disposition = disposition,
            DocumentURI = documentUri,
            EffectiveDirective = effectiveDirective,
            LineNumber = lineNumber,
            OriginalPolicy = originalPolicy,
            Referrer = referrer,
            Sample = sample,
            SourceFile = sourceFile,
            StatusCode = statusCode,
            ViolatedDirective = violatedDirective,
        };
    }

    private static partial Func<StorageEvent> ConstructStorageEvent(JsRealm realm, JsValue[] args)
    {
        var (type, init) = Arguments(realm, args, "StorageEvent", "StorageEventInit");
        var eventInit = init.EventInit();
        var key = init.NullableString("key");
        var newValue = init.NullableString("newValue");
        var oldValue = init.NullableString("oldValue");
        var storageArea = init.Get("storageArea") is { IsNullish: false } area
            ? IdlMarshal.ToInterface<WindowStorage>(realm, area, "Storage")
            : null;
        var url = init.UsvString("url");
        return () => StorageEvent.Create(type, eventInit, key, oldValue, newValue, url, storageArea);
    }

    private static partial Func<PageTransitionEvent> ConstructPageTransitionEvent(JsRealm realm, JsValue[] args)
    {
        var (type, init) = Arguments(realm, args, "PageTransitionEvent", "PageTransitionEventInit");
        var eventInit = init.EventInit();
        var persisted = init.Boolean("persisted");
        return () => new PageTransitionEvent(type, eventInit) { Persisted = persisted };
    }

    // Starling implements neither ViewTransition nor NavigationActivation, so no
    // value converts to one: the members accept only null.
    private static partial Func<PageRevealEvent> ConstructPageRevealEvent(JsRealm realm, JsValue[] args)
    {
        var (type, init) = Arguments(realm, args, "PageRevealEvent", "PageRevealEventInit");
        var eventInit = init.EventInit();
        init.NullOnly("viewTransition", "ViewTransition");
        return () => new PageRevealEvent(type, eventInit);
    }

    private static partial JsValue PageRevealEventViewTransition(JsRealm realm, PageRevealEvent self, JsObject wrapper) => JsValue.Null;

    private static partial Func<PageSwapEvent> ConstructPageSwapEvent(JsRealm realm, JsValue[] args)
    {
        var (type, init) = Arguments(realm, args, "PageSwapEvent", "PageSwapEventInit");
        var eventInit = init.EventInit();
        init.NullOnly("activation", "NavigationActivation");
        init.NullOnly("viewTransition", "ViewTransition");
        return () => new PageSwapEvent(type, eventInit);
    }

    private static partial JsValue PageSwapEventActivation(JsRealm realm, PageSwapEvent self, JsObject wrapper) => JsValue.Null;

    private static partial JsValue PageSwapEventViewTransition(JsRealm realm, PageSwapEvent self, JsObject wrapper) => JsValue.Null;

    private static partial Func<ToggleEvent> ConstructToggleEvent(JsRealm realm, JsValue[] args)
    {
        var (type, init) = Arguments(realm, args, "ToggleEvent", "ToggleEventInit");
        var eventInit = init.EventInit();
        var newState = init.String("newState");
        var oldState = init.String("oldState");
        var source = init.Element("source");
        return () => new ToggleEvent(type, eventInit) { NewState = newState, OldState = oldState, Source = source };
    }

    private static partial Func<CommandEvent> ConstructCommandEvent(JsRealm realm, JsValue[] args)
    {
        var (type, init) = Arguments(realm, args, "CommandEvent", "CommandEventInit");
        var eventInit = init.EventInit();
        var command = init.String("command");
        var source = init.Element("source");
        return () => new CommandEvent(type, eventInit) { Command = command, Source = source };
    }

    // ---- XHR, Web Animations, CSS Containment ------------------------------------

    private static partial Func<ProgressEvent> ConstructProgressEvent(JsRealm realm, JsValue[] args)
    {
        var (type, init) = Arguments(realm, args, "ProgressEvent", "ProgressEventInit");
        var eventInit = init.EventInit();
        var lengthComputable = init.Boolean("lengthComputable");
        var loaded = init.Double("loaded");
        var total = init.Double("total");
        return () => new ProgressEvent(type, eventInit) { LengthComputable = lengthComputable, Loaded = loaded, Total = total };
    }

    private static partial Func<AnimationPlaybackEvent> ConstructAnimationPlaybackEvent(JsRealm realm, JsValue[] args)
    {
        var (type, init) = Arguments(realm, args, "AnimationPlaybackEvent", "AnimationPlaybackEventInit");
        var eventInit = init.EventInit();
        var currentTime = init.NullableDouble("currentTime");
        var timelineTime = init.NullableDouble("timelineTime");
        return () => new AnimationPlaybackEvent(type, eventInit) { CurrentTime = currentTime, TimelineTime = timelineTime };
    }

    // CSSNumberish? does not reduce to double once CSSNumericValue is bound; these times are always the double branch.
    private static partial JsValue AnimationPlaybackEventCurrentTime(JsRealm realm, AnimationPlaybackEvent self, JsObject wrapper) =>
        self.CurrentTime is { } time ? JsValue.Number(time) : JsValue.Null;

    private static partial JsValue AnimationPlaybackEventTimelineTime(JsRealm realm, AnimationPlaybackEvent self, JsObject wrapper) =>
        self.TimelineTime is { } time ? JsValue.Number(time) : JsValue.Null;

    private static partial Func<ContentVisibilityAutoStateChangeEvent> ConstructContentVisibilityAutoStateChangeEvent(JsRealm realm, JsValue[] args)
    {
        var (type, init) = Arguments(realm, args, "ContentVisibilityAutoStateChangeEvent", "ContentVisibilityAutoStateChangeEventInit");
        var eventInit = init.EventInit();
        var skipped = init.Boolean("skipped");
        return () => new ContentVisibilityAutoStateChangeEvent(type, eventInit) { Skipped = skipped };
    }

    // ---- Conversions -------------------------------------------------------------

    // Web IDL §3.7: the required type argument converts first, then the
    // optional dictionary.
    internal static (string Type, InitReader Init) Arguments(JsRealm realm, JsValue[] args, string iface, string dictionary)
    {
        IdlMarshal.RequireArguments(realm, args, 1, iface, "constructor");
        var type = IdlMarshal.ToDomString(realm, args[0]);
        return (type, new InitReader(realm, IdlMarshal.Argument(args, 1), dictionary));
    }

    internal readonly record struct UiInit(int Detail, EventTarget? View, int Which);

    internal readonly record struct MouseInit
    {
        public required short Button { get; init; }
        public required ushort Buttons { get; init; }
        public required double ClientX { get; init; }
        public required double ClientY { get; init; }
        public required double MovementX { get; init; }
        public required double MovementY { get; init; }
        public required EventTarget? RelatedTarget { get; init; }
        public required double ScreenX { get; init; }
        public required double ScreenY { get; init; }
    }

    /// <summary>Reads the members of one init dictionary. The caller reads them in
    /// Web IDL order; each read converts the member or throws a TypeError.</summary>
    internal sealed class InitReader
    {
        private readonly JsRealm _realm;
        private readonly JsObject? _dictionary;
        private readonly string _typeName;

        public InitReader(JsRealm realm, JsValue value, string typeName)
        {
            _realm = realm;
            _typeName = typeName;
            _dictionary = IdlMarshal.ToDictionary(realm, value, typeName);
        }

        public JsValue Get(string member) => IdlMarshal.DictionaryMember(_realm, _dictionary, member);

        public EventInit EventInit()
        {
            var bubbles = Boolean("bubbles");
            var cancelable = Boolean("cancelable");
            var composed = Boolean("composed");
            return new EventInit(bubbles, cancelable, composed);
        }

        public UiInit UiEventInit()
        {
            var detail = Long("detail");
            var view = Window("view");
            var which = UnsignedLong("which");
            return new UiInit(detail, view, which);
        }

        public EventModifiers Modifiers()
        {
            var modifiers = EventModifiers.None;
            void Read(string member, EventModifiers flag)
            {
                if (Boolean(member))
                {
                    modifiers |= flag;
                }
            }

            Read("altKey", EventModifiers.Alt);
            Read("ctrlKey", EventModifiers.Control);
            Read("metaKey", EventModifiers.Meta);
            Read("modifierAltGraph", EventModifiers.AltGraph);
            Read("modifierCapsLock", EventModifiers.CapsLock);
            Read("modifierFn", EventModifiers.Fn);
            Read("modifierFnLock", EventModifiers.FnLock);
            Read("modifierHyper", EventModifiers.Hyper);
            Read("modifierNumLock", EventModifiers.NumLock);
            Read("modifierScrollLock", EventModifiers.ScrollLock);
            Read("modifierSuper", EventModifiers.Super);
            Read("modifierSymbol", EventModifiers.Symbol);
            Read("modifierSymbolLock", EventModifiers.SymbolLock);
            Read("shiftKey", EventModifiers.Shift);
            return modifiers;
        }

        // CSSOM View redefines the MouseEventInit coordinates as double.
        public MouseInit MouseEventInit()
        {
            var button = unchecked((short)Long("button"));
            var buttons = unchecked((ushort)UnsignedLong("buttons"));
            var clientX = Double("clientX");
            var clientY = Double("clientY");
            var movementX = Double("movementX");
            var movementY = Double("movementY");
            var relatedTarget = EventTarget("relatedTarget");
            var screenX = Double("screenX");
            var screenY = Double("screenY");
            return new MouseInit
            {
                Button = button,
                Buttons = buttons,
                ClientX = clientX,
                ClientY = clientY,
                MovementX = movementX,
                MovementY = movementY,
                RelatedTarget = relatedTarget,
                ScreenX = screenX,
                ScreenY = screenY,
            };
        }

        public bool Boolean(string member) => JsValue.ToBoolean(Get(member));

        public int Long(string member) => OptionalLong(member) ?? 0;

        public int? OptionalLong(string member) =>
            Get(member) is { IsUndefined: false } value ? AbstractOperations.ToInt32(_realm, value) : null;

        public int RequiredLong(string member) =>
            AbstractOperations.ToInt32(_realm, IdlMarshal.RequiredMember(_realm, _dictionary, _typeName, member));

        public int UnsignedLong(string member) =>
            Get(member) is { IsUndefined: false } value ? IdlMarshal.ToUnsignedLong(_realm, value) : 0;

        public double Double(string member, double fallback = 0) => OptionalDouble(member) ?? fallback;

        public double? OptionalDouble(string member) =>
            Get(member) is { IsUndefined: false } value ? IdlMarshal.ToDouble(_realm, value) : null;

        public double? NullableDouble(string member) =>
            Get(member) is { IsNullish: false } value ? IdlMarshal.ToDouble(_realm, value) : null;

        // Web IDL §3.2.5 float: a finite double that rounds to a finite float.
        public float Float(string member)
        {
            if (Get(member) is not { IsUndefined: false } value)
            {
                return 0;
            }

            var number = (float)IdlMarshal.ToDouble(_realm, value);
            return float.IsFinite(number)
                ? number
                : throw new JsThrow(_realm.NewTypeError($"The '{member}' member of {_typeName} is outside the range of float."));
        }

        public string String(string member) =>
            Get(member) is { IsUndefined: false } value ? IdlMarshal.ToDomString(_realm, value) : "";

        public string UsvString(string member) =>
            Get(member) is { IsUndefined: false } value ? IdlMarshal.ToUsvString(_realm, value) : "";

        public string? NullableString(string member) =>
            Get(member) is { IsNullish: false } value ? IdlMarshal.ToDomString(_realm, value) : null;

        public JsValue Any(string member, JsValue fallback) => Get(member) is { IsUndefined: false } value ? value : fallback;

        public EventTarget? EventTarget(string member) => Get(member) is { IsNullish: false } value ? ToEventTarget(member, value) : null;

        public EventTarget RequiredEventTarget(string member) =>
            ToEventTarget(member, IdlMarshal.RequiredMember(_realm, _dictionary, _typeName, member));

        private EventTarget ToEventTarget(string member, JsValue value) =>
            EventTargetBinding.ResolveHost(value)
            ?? throw new JsThrow(_realm.NewTypeError($"The '{member}' member of {_typeName} is not an EventTarget."));

        public Element? Element(string member) =>
            Get(member) is { IsNullish: false } value
                ? DomWrappers.UnwrapElement(value)
                    ?? throw new JsThrow(_realm.NewTypeError($"The '{member}' member of {_typeName} is not an Element."))
                : null;

        public EventTarget? Window(string member) => EventsBindings.ToWindow(_realm, Get(member), $"The '{member}' member of {_typeName}");

        public TouchType TouchType(string member)
        {
            if (Get(member) is not { IsUndefined: false } value)
            {
                return Dom.Events.TouchType.Direct;
            }

            return IdlMarshal.ToDomString(_realm, value) switch
            {
                "direct" => Dom.Events.TouchType.Direct,
                "stylus" => Dom.Events.TouchType.Stylus,
                var other => throw new JsThrow(_realm.NewTypeError($"'{other}' is not a valid TouchType.")),
            };
        }

        public List<T> Sequence<T>(string member, Func<JsValue, T> convert)
        {
            if (Get(member) is not { IsUndefined: false } value)
            {
                return [];
            }

            if (!value.IsObject)
            {
                throw new JsThrow(_realm.NewTypeError($"The '{member}' member of {_typeName} is not a sequence."));
            }

            var vm = _realm.ActiveVm;
            var record = AbstractOperations.GetIterator(_realm, vm, value);
            var items = new List<T>();
            while (AbstractOperations.IteratorStep(_realm, vm, ref record) is { } step)
            {
                items.Add(convert(AbstractOperations.IteratorValue(vm, step)));
            }

            return items;
        }

        public void NullOnly(string member, string interfaceName)
        {
            if (Get(member) is { IsNullish: false })
            {
                throw new JsThrow(_realm.NewTypeError($"The '{member}' member of {_typeName} is not a {interfaceName}."));
            }
        }
    }

    /// <summary>Converts the arguments of a legacy <c>init*Event</c> method. Every
    /// argument after the first is optional and defaults to false, 0, "" or null.</summary>
    private readonly struct LegacyArguments
    {
        private readonly JsRealm _realm;
        private readonly JsValue[] _args;
        private readonly string _operation;

        public LegacyArguments(JsRealm realm, JsValue[] args, string iface, string operation)
        {
            IdlMarshal.RequireArguments(realm, args, 1, iface, operation);
            _realm = realm;
            _args = args;
            _operation = operation;
        }

        private JsValue At(int index) => IdlMarshal.Argument(_args, index);

        public string String(int index) => At(index) is { IsUndefined: false } value ? IdlMarshal.ToDomString(_realm, value) : "";

        public bool Boolean(int index) => JsValue.ToBoolean(At(index));

        public int Long(int index) => At(index) is { IsUndefined: false } value ? AbstractOperations.ToInt32(_realm, value) : 0;

        public int UnsignedLong(int index) => At(index) is { IsUndefined: false } value ? IdlMarshal.ToUnsignedLong(_realm, value) : 0;

        public EventTarget? Window(int index) => ToWindow(_realm, At(index), $"Argument {index + 1} of {_operation}");

        public EventTarget? EventTarget(int index) =>
            At(index) is { IsNullish: false } value
                ? EventTargetBinding.ResolveHost(value)
                    ?? throw new JsThrow(_realm.NewTypeError($"Argument {index + 1} of {_operation} is not an EventTarget."))
                : null;
    }

    // Web IDL: a Window? value is null, undefined or a Window object.
    private static EventTarget? ToWindow(JsRealm realm, JsValue value, string what)
    {
        if (value.IsNullish)
        {
            return null;
        }

        return EventTargetBinding.ResolveHost(value) is { } host && EventTargetBinding.IsWindowTarget(host)
            ? host
            : throw new JsThrow(realm.NewTypeError($"{what} is not a Window."));
    }
}
