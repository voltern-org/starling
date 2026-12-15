// SPDX-License-Identifier: Apache-2.0
using System.Collections.Frozen;
using System.Runtime.CompilerServices;
using Starling.Bindings.Streams;
using Starling.Loop;
using Starling.Css.Animations;
using Starling.Css.Cascade;
using Starling.Css.Cssom;
using Starling.Css.Properties;
using Starling.Css.Selectors;
using Starling.Css.WebAnimations;
using Starling.Dom;
using Starling.Dom.Events;
using Starling.Js.Intrinsics;
using Starling.Js.Runtime;
using CssAnimationTimeline = Starling.Css.Animations.AnimationTimeline;

namespace Starling.Bindings;

/// <summary>
/// Binds the Web Animations API to the document's animation model in
/// <see cref="DocumentAnimations"/>: script and CSS animations are the same
/// <see cref="WebAnimation"/> objects that style sampling composites, so
/// controlling one from script changes what paints. Converts the Web IDL
/// dictionaries and keyframe arguments at this boundary.
/// </summary>
internal static class WebAnimationsBinding
{
    private static readonly ConditionalWeakTable<AnimationPromise, JsPromise> Promises = [];

    // Web Animations 1 §6.6.4: the animatable properties by IDL attribute
    // name. Animation, transition and writing-direction properties are not
    // animatable.
    private static readonly FrozenDictionary<string, string> CssNameByIdlName = BuildIdlNames();

    // Keyframes and per-property value lists past this length are rejected,
    // so a script iterator cannot grow an effect without bound.
    internal const int MaxKeyframeListLength = 10_000;

    /// <summary>Installs the interfaces and connects the document's animation
    /// model to the realm's microtask queue and event dispatch.</summary>
    public static void Install(JsRuntime runtime, Document document)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(document);
        var realm = runtime.Realm;
        AnimationBindings.Install(realm);
        IdlInterfaces.RegisterWrapper<WebAnimation>(realm, (prototype, animation) =>
        {
            var wrapper = new IdlInterfaces.PlatformObject(realm, prototype, animation);
            EventTargetBinding.BindWrapper(wrapper, new InMemoryEventTarget());
            return wrapper;
        });
        Generated.DeclarativeMembersGenerated.Install(realm, "Animation");

        var animations = CssAnimationTimeline.For(document).Document;
        animations.MicrotaskQueue = task => realm.Microtasks.Enqueue(task);
        animations.TaskQueue = task =>
        {
            if (!MessagingBinding.TryQueueTask(realm, task))
            {
                realm.Microtasks.Enqueue(task);
            }
        };
        animations.EventDispatcher = record => Dispatch(realm, record);
        animations.ScriptScope = step => runtime.WithActiveVm(step);
    }

    /// <summary>Makes <paramref name="loop"/> the document's animation clock:
    /// each frame runs "update animations and send events" before the
    /// animation frame callbacks, so <c>document.timeline.currentTime</c>
    /// equals their timestamp. Disposing detaches the clock.</summary>
    public static IDisposable AttachFrameClock(JsRuntime runtime, Document document, WebEventLoop loop)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(loop);
        var timeline = CssAnimationTimeline.For(document);
        void Update(double now)
        {
            timeline.Document.AdvanceClock(FrameClockSource.Script, now);
            timeline.UpdateAnimationsAndSendEvents();
            // Media positions move before the animation frame callbacks, so those callbacks read this frame's time.
            HtmlMediaElements.Advance(document, timeline.Document.Now);
        }

        void RunVideoFrameCallbacks(double now) => MediaBindings.RunVideoFrameCallbacks(runtime, document, now);

        loop.UpdateAnimations = Update;
        loop.RunVideoFrameCallbacks = RunVideoFrameCallbacks;
        return new FrameClock(loop, Update, RunVideoFrameCallbacks);
    }

    private sealed class FrameClock(WebEventLoop loop, Action<double> update, Action<double> videoFrames) : IDisposable
    {
        public void Dispose()
        {
            if (loop.UpdateAnimations == update)
            {
                loop.UpdateAnimations = null;
            }

            if (loop.RunVideoFrameCallbacks == videoFrames)
            {
                loop.RunVideoFrameCallbacks = null;
            }
        }
    }

    private static void Dispatch(JsRealm realm, AnimationPlaybackEventRecord record)
    {
        if (EventTargetBinding.ResolveHost(IdlInterfaces.Wrap(realm, record.Animation)) is not { } target)
        {
            return;
        }

        var ev = new AnimationPlaybackEvent(record.Type)
        {
            CurrentTime = record.CurrentTime,
            TimelineTime = record.TimelineTime,
        };
        ev.IsTrusted = true;
        target.DispatchEvent(ev);
    }

    private static DocumentAnimations Home(JsRealm realm) =>
        CssAnimationTimeline.For(WindowBinding.AssociatedDocument(realm)).Document;

    // ----- Element.animate / getAnimations -------------------------------------

    /// <summary><c>element.animate(keyframes, options)</c> (Web Animations 1 §6.3).</summary>
    public static JsValue Animate(JsRealm realm, Element element, JsValue[] args)
    {
        IdlMarshal.RequireArguments(realm, args, 1, "Element", "animate");
        var keyframes = ProcessKeyframes(realm, args[0]);
        var options = IdlMarshal.Argument(args, 1);
        var (timing, composite, pseudoElement, dictionary) = ReadEffectOptions(realm, options);
        string id = string.Empty;
        WebTimeline? timeline = Home(realm).Timeline;
        if (dictionary is not null)
        {
            var idValue = IdlMarshal.DictionaryMember(realm, dictionary, "id");
            if (!idValue.IsUndefined)
            {
                id = IdlMarshal.ToDomString(realm, idValue);
            }

            var timelineValue = IdlMarshal.DictionaryMember(realm, dictionary, "timeline");
            if (!timelineValue.IsUndefined)
            {
                timeline = IdlMarshal.ToNullableInterface<WebTimeline>(realm, timelineValue, "AnimationTimeline");
            }
        }

        var effect = new KeyframeEffect(element, keyframes, timing) { Composite = composite, PseudoElement = pseudoElement };
        var animation = new WebAnimation(Home(realm), effect, timeline) { Id = id };
        animation.Play();
        return IdlInterfaces.Wrap(realm, animation);
    }

    /// <summary><c>element.getAnimations(options)</c>: the relevant animations
    /// of the element, or of its subtree with <c>subtree: true</c>.</summary>
    public static JsValue GetElementAnimations(JsRealm realm, Element element, JsValue[] args)
    {
        FlushStyle(realm);
        var dictionary = IdlMarshal.ToDictionary(realm, IdlMarshal.Argument(args, 0), "GetAnimationsOptions");
        var pseudoValue = IdlMarshal.DictionaryMember(realm, dictionary, "pseudoElement");
        var pseudo = pseudoValue.IsNullish ? null : ParsePseudoElement(realm, IdlMarshal.ToDomString(realm, pseudoValue));
        var subtreeValue = IdlMarshal.DictionaryMember(realm, dictionary, "subtree");
        var subtree = !subtreeValue.IsUndefined && JsValue.ToBoolean(subtreeValue);
        return WrapAll(realm, Home(realm).GetAnimations((target, targetPseudo) =>
        {
            if (pseudo is not null)
            {
                return ReferenceEquals(target, element) && targetPseudo == pseudo;
            }

            return subtree ? element.Contains(target) : ReferenceEquals(target, element) && targetPseudo is null;
        }));
    }

    /// <summary><c>getAnimations()</c> on a document or shadow root: the
    /// relevant animations whose target is in that tree.</summary>
    public static JsValue GetTreeAnimations(JsRealm realm, Node root)
    {
        FlushStyle(realm);
        return WrapAll(realm, Home(realm).GetAnimations((target, _) => ReferenceEquals(target.GetRootNode(default), root)));
    }

    /// <summary>Applies pending style changes, as CSS Animations 2 and CSS
    /// Transitions 2 require before reporting animation state.</summary>
    internal static void FlushStyle(JsRealm realm) => WindowBinding.LayoutHostForRealm(realm)?.FlushStyle();

    /// <summary>Applies pending style changes before a read of an animation
    /// that style owns.</summary>
    internal static void FlushStyleFor(JsRealm realm, WebAnimation? animation)
    {
        if (animation is CssAnimation or CssTransition)
        {
            FlushStyle(realm);
        }
    }

    private static JsValue WrapAll(JsRealm realm, IReadOnlyList<WebAnimation> animations)
    {
        var items = new List<JsValue>(animations.Count);
        foreach (var animation in animations)
        {
            items.Add(IdlInterfaces.Wrap(realm, animation));
        }

        return JsValue.Object(new JsArray(realm, items));
    }

    // ----- promises ----------------------------------------------------------

    /// <summary>The script promise of <paramref name="promise"/>, created on
    /// first access. Rejections are marked handled, as Web Animations 1 requires.</summary>
    internal static JsValue Promise(JsRealm realm, AnimationPromise promise, JsObject wrapper)
    {
        if (Promises.TryGetValue(promise, out var existing))
        {
            return JsValue.Object(existing);
        }

        var created = StreamPromises.New(realm);
        Promises.Add(promise, created);
        promise.WhenSettled(settled =>
        {
            if (settled.State == AnimationPromiseState.Fulfilled)
            {
                StreamPromises.Resolve(realm, created, JsValue.Object(wrapper));
            }
            else
            {
                StreamPromises.MarkAsHandled(created);
                StreamPromises.Reject(realm, created, DomExceptionBinding.Make(realm, "AbortError", "The animation was canceled."));
            }
        });
        return JsValue.Object(created);
    }

    // ----- timing dictionaries ----------------------------------------------

    /// <summary>Reads <c>(unrestricted double or KeyframeEffectOptions)</c>.
    /// Returns the dictionary object for callers that read derived members.</summary>
    internal static (EffectTiming Timing, CompositeOperation Composite, string? PseudoElement, JsObject? Dictionary) ReadEffectOptions(JsRealm realm, JsValue value)
    {
        if (!value.IsNullish && !value.IsObject)
        {
            var duration = AbstractOperations.ToNumber(realm, value);
            return (ApplyTiming(realm, EffectTiming.Default, new OptionalEffectTiming { Duration = new IterationDuration.Milliseconds(duration) }), CompositeOperation.Replace, null, null);
        }

        var dictionary = IdlMarshal.ToDictionary(realm, value, "KeyframeEffectOptions");
        var timing = ApplyTiming(realm, EffectTiming.Default, ReadTiming(realm, dictionary));
        var compositeValue = IdlMarshal.DictionaryMember(realm, dictionary, "composite");
        var composite = compositeValue.IsUndefined ? CompositeOperation.Replace : IdlMarshal.ToDomString(realm, compositeValue) switch
        {
            "replace" => CompositeOperation.Replace,
            "add" => CompositeOperation.Add,
            "accumulate" => CompositeOperation.Accumulate,
            var other => throw new JsThrow(realm.NewTypeError($"'{other}' is not a valid CompositeOperation.")),
        };

        var pseudoValue = IdlMarshal.DictionaryMember(realm, dictionary, "pseudoElement");
        var pseudo = pseudoValue.IsNullish ? null : ParsePseudoElement(realm, IdlMarshal.ToDomString(realm, pseudoValue));
        return (timing, composite, pseudo, dictionary);
    }

    // Web IDL converts the EffectTiming members in lexicographic order.
    private static OptionalEffectTiming ReadTiming(JsRealm realm, JsObject? dictionary)
    {
        double? delay = null;
        PlaybackDirection? direction = null;
        IterationDuration? duration = null;
        string? easingText = null;
        double? endDelay = null;
        FillMode? fill = null;
        double? iterationStart = null;
        double? iterations = null;

        var value = IdlMarshal.DictionaryMember(realm, dictionary, "delay");
        if (!value.IsUndefined)
        {
            delay = IdlMarshal.ToDouble(realm, value);
        }

        value = IdlMarshal.DictionaryMember(realm, dictionary, "direction");
        if (!value.IsUndefined)
        {
            direction = IdlMarshal.ToDomString(realm, value) switch
            {
                "normal" => PlaybackDirection.Normal,
                "reverse" => PlaybackDirection.Reverse,
                "alternate" => PlaybackDirection.Alternate,
                "alternate-reverse" => PlaybackDirection.AlternateReverse,
                var other => throw new JsThrow(realm.NewTypeError($"'{other}' is not a valid PlaybackDirection.")),
            };
        }

        value = IdlMarshal.DictionaryMember(realm, dictionary, "duration");
        if (!value.IsUndefined)
        {
            if (value.IsNumber)
            {
                duration = new IterationDuration.Milliseconds(value.AsNumber);
            }
            else
            {
                var text = IdlMarshal.ToDomString(realm, value);
                duration = text == "auto"
                    ? IterationDuration.Auto.Value
                    : throw new JsThrow(realm.NewTypeError($"'{text}' is not a valid duration."));
            }
        }

        value = IdlMarshal.DictionaryMember(realm, dictionary, "easing");
        if (!value.IsUndefined)
        {
            easingText = IdlMarshal.ToDomString(realm, value);
        }

        value = IdlMarshal.DictionaryMember(realm, dictionary, "endDelay");
        if (!value.IsUndefined)
        {
            endDelay = IdlMarshal.ToDouble(realm, value);
        }

        value = IdlMarshal.DictionaryMember(realm, dictionary, "fill");
        if (!value.IsUndefined)
        {
            fill = IdlMarshal.ToDomString(realm, value) switch
            {
                "none" => FillMode.None,
                "forwards" => FillMode.Forwards,
                "backwards" => FillMode.Backwards,
                "both" => FillMode.Both,
                "auto" => FillMode.Auto,
                var other => throw new JsThrow(realm.NewTypeError($"'{other}' is not a valid FillMode.")),
            };
        }

        value = IdlMarshal.DictionaryMember(realm, dictionary, "iterationStart");
        if (!value.IsUndefined)
        {
            iterationStart = IdlMarshal.ToDouble(realm, value);
        }

        value = IdlMarshal.DictionaryMember(realm, dictionary, "iterations");
        if (!value.IsUndefined)
        {
            iterations = AbstractOperations.ToNumber(realm, value);
        }

        Easing? easing = null;
        if (easingText is not null)
        {
            easing = Easing.TryParse(easingText, out var parsed)
                ? parsed
                : throw new JsThrow(realm.NewTypeError($"'{easingText}' is not a valid easing."));
        }

        return new OptionalEffectTiming
        {
            Delay = delay,
            Direction = direction,
            Duration = duration,
            Easing = easing,
            EndDelay = endDelay,
            Fill = fill,
            IterationStart = iterationStart,
            Iterations = iterations,
        };
    }

    private static EffectTiming ApplyTiming(JsRealm realm, EffectTiming timing, OptionalEffectTiming update)
    {
        var result = timing.With(update, out var error);
        return error is null ? result : throw new JsThrow(realm.NewTypeError(error));
    }

    private static JsObject TimingObject(JsRealm realm, EffectTiming timing, bool computed)
    {
        var o = new JsObject(realm.ObjectPrototype);
        Set(o, "delay", JsValue.Number(timing.Delay));
        Set(o, "direction", JsValue.String(timing.Direction switch
        {
            PlaybackDirection.Reverse => "reverse",
            PlaybackDirection.Alternate => "alternate",
            PlaybackDirection.AlternateReverse => "alternate-reverse",
            _ => "normal",
        }));
        Set(o, "duration", computed || timing.Duration is IterationDuration.Milliseconds
            ? JsValue.Number(timing.IterationDurationMs)
            : JsValue.String("auto"));
        Set(o, "easing", JsValue.String(timing.Easing.Text));
        Set(o, "endDelay", JsValue.Number(timing.EndDelay));
        Set(o, "fill", JsValue.String((computed ? timing.ResolvedFill : timing.Fill) switch
        {
            FillMode.None => "none",
            FillMode.Forwards => "forwards",
            FillMode.Backwards => "backwards",
            FillMode.Both => "both",
            _ => "auto",
        }));
        Set(o, "iterationStart", JsValue.Number(timing.IterationStart));
        Set(o, "iterations", JsValue.Number(timing.Iterations));
        return o;
    }

    internal static JsValue GetTiming(JsRealm realm, AnimationEffect effect) =>
        JsValue.Object(TimingObject(realm, effect.Timing, computed: false));

    internal static JsValue GetComputedTiming(JsRealm realm, AnimationEffect effect)
    {
        var computed = effect.ComputedTiming;
        var o = TimingObject(realm, effect.Timing, computed: true);
        Set(o, "activeDuration", JsValue.Number(effect.Timing.ActiveDuration));
        Set(o, "currentIteration", Nullable(computed.CurrentIteration));
        Set(o, "endTime", JsValue.Number(effect.Timing.EndTime));
        Set(o, "localTime", Nullable(computed.LocalTime));
        Set(o, "progress", Nullable(computed.Progress));
        return JsValue.Object(o);
    }

    internal static JsValue UpdateTiming(JsRealm realm, AnimationEffect effect, JsValue[] args)
    {
        var dictionary = IdlMarshal.ToDictionary(realm, IdlMarshal.Argument(args, 0), "OptionalEffectTiming");
        var update = ReadTiming(realm, dictionary);
        if (effect.UpdateTiming(update) is { } error)
        {
            throw new JsThrow(realm.NewTypeError(error));
        }

        return JsValue.Undefined;
    }

    // ----- keyframes ---------------------------------------------------------

    /// <summary>Web Animations 1 §6.6.4 "process a keyframes argument".</summary>
    internal static IReadOnlyList<EffectKeyframe> ProcessKeyframes(JsRealm realm, JsValue value)
    {
        if (value.IsNullish)
        {
            return [];
        }

        if (!value.IsObject)
        {
            throw new JsThrow(realm.NewTypeError("Keyframes must be an object or null."));
        }

        var vm = realm.ActiveVm;
        IReadOnlyList<KeyframeInput> inputs;
        var method = AbstractOperations.GetMethod(vm, value, SymbolCtor.Iterator);
        if (!method.IsUndefined)
        {
            var iterator = AbstractOperations.Call(vm, method, value, []);
            if (!iterator.IsObject)
            {
                throw new JsThrow(realm.NewTypeError("The keyframes iterator is not an object."));
            }

            var record = new IteratorRecord(iterator, AbstractOperations.Get(vm, iterator.AsObject, "next"), Done: false);
            var list = new List<KeyframeInput>();
            while (AbstractOperations.IteratorStep(realm, vm, ref record) is { } step)
            {
                CheckListLength(realm, vm, record, list.Count);
                var item = AbstractOperations.IteratorValue(vm, step);
                if (!item.IsNullish && !item.IsObject)
                {
                    throw new JsThrow(realm.NewTypeError("A keyframe must be an object."));
                }

                list.Add(ReadKeyframe(realm, item));
            }

            inputs = list;
        }
        else
        {
            inputs = ReadPropertyIndexed(realm, value.AsObject);
        }

        var keyframes = KeyframeList.Create(inputs, out var error);
        return error is null ? keyframes : throw new JsThrow(realm.NewTypeError(error));
    }

    private static KeyframeInput ReadKeyframe(JsRealm realm, JsValue item)
    {
        var dictionary = item.IsObject ? item.AsObject : null;
        var compositeValue = IdlMarshal.DictionaryMember(realm, dictionary, "composite");
        var composite = compositeValue.IsUndefined ? null : ParseComposite(realm, compositeValue);
        var easingValue = IdlMarshal.DictionaryMember(realm, dictionary, "easing");
        var easingText = easingValue.IsUndefined ? "linear" : IdlMarshal.ToDomString(realm, easingValue);
        var offsetValue = IdlMarshal.DictionaryMember(realm, dictionary, "offset");
        double? offset = offsetValue.IsNullish ? null : IdlMarshal.ToDouble(realm, offsetValue);
        var properties = new List<KeyframeProperty>();
        if (dictionary is not null)
        {
            foreach (var (idlName, cssName) in AnimationProperties(dictionary))
            {
                var text = IdlMarshal.ToDomString(realm, AbstractOperations.Get(realm.ActiveVm, dictionary, idlName));
                properties.Add(KeyframeProperty.Parse(cssName, text));
            }
        }

        return new KeyframeInput(offset, ParseEasing(realm, easingText), composite, properties);
    }

    private static IReadOnlyList<KeyframeInput> ReadPropertyIndexed(JsRealm realm, JsObject dictionary)
    {
        var compositeValue = IdlMarshal.DictionaryMember(realm, dictionary, "composite");
        var composites = new List<CompositeOperation?>();
        foreach (var item in StringOrSequence(realm, compositeValue))
        {
            composites.Add(ParseComposite(realm, JsValue.String(item)));
        }

        var easingValue = IdlMarshal.DictionaryMember(realm, dictionary, "easing");
        var easingTexts = StringOrSequence(realm, easingValue);
        var offsetValue = IdlMarshal.DictionaryMember(realm, dictionary, "offset");
        var offsets = new List<double?>();
        if (IsSequence(realm, offsetValue, out var offsetItems))
        {
            foreach (var item in offsetItems)
            {
                offsets.Add(item.IsNull ? null : IdlMarshal.ToDouble(realm, item));
            }
        }
        else if (!offsetValue.IsNullish)
        {
            offsets.Add(IdlMarshal.ToDouble(realm, offsetValue));
        }

        var properties = new List<(string Name, IReadOnlyList<string> Values)>();
        foreach (var (idlName, cssName) in AnimationProperties(dictionary))
        {
            properties.Add((cssName, StringOrSequence(realm, AbstractOperations.Get(realm.ActiveVm, dictionary, idlName))));
        }

        // Every easing is validated, including the ones past the last keyframe.
        var easings = new List<Easing>(easingTexts.Count);
        foreach (var text in easingTexts)
        {
            easings.Add(ParseEasing(realm, text));
        }

        return KeyframeList.FromPropertyIndexed(properties, offsets, easings, composites);
    }

    // Undefined gives an empty list, as the BasePropertyIndexedKeyframe
    // defaults are empty sequences.
    private static List<string> StringOrSequence(JsRealm realm, JsValue value)
    {
        if (value.IsUndefined)
        {
            return [];
        }

        if (IsSequence(realm, value, out var items))
        {
            var strings = new List<string>(items.Count);
            foreach (var item in items)
            {
                strings.Add(IdlMarshal.ToDomString(realm, item));
            }

            return strings;
        }

        return [IdlMarshal.ToDomString(realm, value)];
    }

    private static bool IsSequence(JsRealm realm, JsValue value, out List<JsValue> items)
    {
        items = [];
        if (!value.IsObject)
        {
            return false;
        }

        var vm = realm.ActiveVm;
        var method = AbstractOperations.GetMethod(vm, value, SymbolCtor.Iterator);
        if (method.IsUndefined)
        {
            return false;
        }

        var iterator = AbstractOperations.Call(vm, method, value, []);
        if (!iterator.IsObject)
        {
            throw new JsThrow(realm.NewTypeError("The iterator method did not return an object."));
        }

        var record = new IteratorRecord(iterator, AbstractOperations.Get(vm, iterator.AsObject, "next"), Done: false);
        while (AbstractOperations.IteratorStep(realm, vm, ref record) is { } step)
        {
            CheckListLength(realm, vm, record, items.Count);
            items.Add(AbstractOperations.IteratorValue(vm, step));
        }

        return true;
    }

    private static void CheckListLength(JsRealm realm, JsVm? vm, IteratorRecord record, int count)
    {
        if (count >= MaxKeyframeListLength)
        {
            AbstractOperations.IteratorClose(vm, record, isThrowing: true);
            throw new JsThrow(realm.NewRangeError($"A keyframe list may have at most {MaxKeyframeListLength} entries."));
        }
    }

    // The animatable properties and custom properties among the object's own
    // enumerable keys, in code point order of their IDL names.
    private static List<(string IdlName, string CssName)> AnimationProperties(JsObject dictionary)
    {
        var result = new List<(string IdlName, string CssName)>();
        foreach (var key in dictionary.EnumerableKeys())
        {
            if (key.StartsWith("--", StringComparison.Ordinal))
            {
                result.Add((key, key));
            }
            else if (CssNameByIdlName.TryGetValue(key, out var cssName))
            {
                result.Add((key, cssName));
            }
        }

        result.Sort((a, b) => string.CompareOrdinal(a.IdlName, b.IdlName));
        return result;
    }

    internal static JsValue GetKeyframes(JsRealm realm, KeyframeEffect effect)
    {
        var frames = effect.Keyframes;
        var items = new List<JsValue>(frames.Count);
        foreach (var frame in frames)
        {
            var o = new JsObject(realm.ObjectPrototype);
            Set(o, "composite", JsValue.String(frame.Composite switch
            {
                CompositeOperation.Replace => "replace",
                CompositeOperation.Add => "add",
                CompositeOperation.Accumulate => "accumulate",
                _ => "auto",
            }));
            Set(o, "computedOffset", JsValue.Number(frame.ComputedOffset));
            Set(o, "easing", JsValue.String(frame.Easing.Text));
            Set(o, "offset", Nullable(frame.Offset));
            foreach (var property in frame.Properties)
            {
                Set(o, IdlName(property.Name), JsValue.String(property.Text));
            }

            items.Add(JsValue.Object(o));
        }

        return JsValue.Object(new JsArray(realm, items));
    }

    // Web Animations 1 §6.6.4 "animation property name to IDL attribute name".
    private static string IdlName(string cssName) => cssName switch
    {
        "float" => "cssFloat",
        "offset" => "cssOffset",
        _ when cssName.StartsWith("--", StringComparison.Ordinal) => cssName,
        _ => NodeBindings.KebabToCamelPublic(cssName),
    };

    private static FrozenDictionary<string, string> BuildIdlNames()
    {
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var cssName in PropertyRegistry.SupportedNames)
        {
            if (cssName.StartsWith("-webkit-", StringComparison.Ordinal)
                || cssName.StartsWith("animation", StringComparison.Ordinal)
                || cssName.StartsWith("transition", StringComparison.Ordinal)
                || cssName is "direction" or "unicode-bidi" or "writing-mode" or "text-orientation" or "will-change" or "all")
            {
                continue;
            }

            names.TryAdd(IdlName(cssName), cssName);
        }

        return names.ToFrozenDictionary(StringComparer.Ordinal);
    }

    private static CompositeOperation? ParseComposite(JsRealm realm, JsValue value) => IdlMarshal.ToDomString(realm, value) switch
    {
        "replace" => CompositeOperation.Replace,
        "add" => CompositeOperation.Add,
        "accumulate" => CompositeOperation.Accumulate,
        "auto" => null,
        var other => throw new JsThrow(realm.NewTypeError($"'{other}' is not a valid composite operation.")),
    };

    private static Easing ParseEasing(JsRealm realm, string text) =>
        Easing.TryParse(text, out var easing) ? easing : throw new JsThrow(realm.NewTypeError($"'{text}' is not a valid easing."));

    /// <summary>A <c>&lt;pseudo-element-selector&gt;</c> in its two-colon
    /// form. The legacy one-colon forms are accepted. Throws a
    /// <c>SyntaxError</c> DOMException for anything else.</summary>
    internal static string ParsePseudoElement(JsRealm realm, string text)
    {
        string? name = null;
        if (text.StartsWith("::", StringComparison.Ordinal))
        {
            name = text[2..];
        }
        else if (text is ":before" or ":after" or ":first-line" or ":first-letter")
        {
            name = text[1..];
        }

        if (name is null || PseudoElementHelpers.FromName(name) is PseudoElement.Unknown or PseudoElement.Part or PseudoElement.Slotted)
        {
            throw DomExceptionBinding.Throw(realm, "SyntaxError", $"'{text}' is not a valid pseudo-element selector.");
        }

        return "::" + name.ToLowerInvariant();
    }

    // ----- commitStyles ------------------------------------------------------

    /// <summary>Web Animations 1 <c>commitStyles()</c>: writes the effect
    /// stack's value up to this animation into the target's inline style.</summary>
    internal static void CommitStyles(JsRealm realm, WebAnimation animation)
    {
        FlushStyle(realm);
        if (animation.Effect is not KeyframeEffect { Target: { } target } effect)
        {
            return;
        }

        if (effect.PseudoElement is not null)
        {
            throw DomExceptionBinding.Throw(realm, "NoModificationAllowedError", "Cannot commit the styles of a pseudo-element.");
        }

        if (WindowBinding.LayoutHostForRealm(realm) is not { } host || !host.TryGetBoundingClientRect(target, out _))
        {
            throw DomExceptionBinding.Throw(realm, "InvalidStateError", "Cannot commit the styles of an element that is not rendered.");
        }

        var inline = new InlineStyleDeclaration(target);
        foreach (var key in effect.TargetProperties().ToArray())
        {
            if (key is AnimatedProperty.Custom custom)
            {
                if (target.OwnerDocument is { } document
                    && CssAnimationTimeline.For(document).Compositor.CommitValue(animation, target, custom) is { } tokens)
                {
                    inline.SetProperty(custom.Name, ComputedStyle.SerializeCustomProperty(tokens), string.Empty);
                }

                continue;
            }

            if (key is not AnimatedProperty.Standard { Id: var property })
            {
                continue;
            }

            var name = key.Name;
            var baseText = host.GetBaseComputedProperty(target, name);
            var underlying = baseText.Length > 0 && KeyframeProperty.Parse(name, baseText).Longhands is [var parsed, ..] && parsed.Property.Equals(key)
                ? parsed.Value
                : PropertyRegistry.InitialValue(property);
            if (animation.Home.SampleThrough(animation, target, property, underlying) is { } value)
            {
                inline.SetProperty(name, ComputedStyle.ToCssText(value), string.Empty);
            }
        }
    }

    // ----- helpers -----------------------------------------------------------

    internal static double? ToNullableDouble(JsRealm realm, JsValue value) =>
        value.IsNull ? null : IdlMarshal.ToDouble(realm, value);

    internal static JsValue Nullable(double? value) => value is { } v ? JsValue.Number(v) : JsValue.Null;

    private static void Set(JsObject o, string key, JsValue value) =>
        o.DefineOwnProperty(key, PropertyDescriptor.Data(value, writable: true, enumerable: true, configurable: true));
}

internal static partial class AnimationBindings
{
    private static partial JsValue AnimationTimelineCurrentTime(JsRealm realm, WebTimeline self, JsObject wrapper) =>
        WebAnimationsBinding.Nullable(self.CurrentTime);

    // Document timelines are monotonic: they have no duration.
    private static partial JsValue AnimationTimelineDuration(JsRealm realm, WebTimeline self, JsObject wrapper) => JsValue.Null;

    private static partial JsValue AnimationTimelinePlay(JsRealm realm, WebTimeline self, JsObject wrapper, AnimationEffect? effect)
    {
        var animation = new WebAnimation(Home(realm, self), effect, self);
        animation.Play();
        return IdlInterfaces.Wrap(realm, animation);
    }

    private static partial Func<Starling.Css.WebAnimations.DocumentTimeline> ConstructDocumentTimeline(JsRealm realm, JsValue[] args)
    {
        var dictionary = IdlMarshal.ToDictionary(realm, IdlMarshal.Argument(args, 0), "DocumentTimelineOptions");
        var originValue = IdlMarshal.DictionaryMember(realm, dictionary, "originTime");
        var originTime = originValue.IsUndefined ? 0 : IdlMarshal.ToDouble(realm, originValue);
        var home = CssAnimationTimeline.For(WindowBinding.AssociatedDocument(realm)).Document;
        return () => new Starling.Css.WebAnimations.DocumentTimeline(home, originTime);
    }

    private static partial JsValue AnimationEffectGetTiming(JsRealm realm, AnimationEffect self, JsObject wrapper) =>
        WebAnimationsBinding.GetTiming(realm, self);

    private static partial JsValue AnimationEffectGetComputedTiming(JsRealm realm, AnimationEffect self, JsObject wrapper)
    {
        WebAnimationsBinding.FlushStyleFor(realm, self.Animation);
        return WebAnimationsBinding.GetComputedTiming(realm, self);
    }

    private static partial JsValue AnimationEffectUpdateTiming(JsRealm realm, AnimationEffect self, JsValue[] args) =>
        WebAnimationsBinding.UpdateTiming(realm, self, args);

    private static partial JsValue GetKeyframeEffectPseudoElement(JsRealm realm, KeyframeEffect self, JsObject wrapper) =>
        IdlMarshal.WrapString(self.PseudoElement);

    private static partial void SetKeyframeEffectPseudoElement(JsRealm realm, KeyframeEffect self, JsObject wrapper, JsValue value) =>
        self.PseudoElement = value.IsNull ? null : WebAnimationsBinding.ParsePseudoElement(realm, IdlMarshal.ToDomString(realm, value));

    private static partial JsValue KeyframeEffectGetKeyframes(JsRealm realm, KeyframeEffect self, JsObject wrapper) =>
        WebAnimationsBinding.GetKeyframes(realm, self);

    private static partial JsValue KeyframeEffectSetKeyframes(JsRealm realm, KeyframeEffect self, JsValue[] args)
    {
        self.SetKeyframes(WebAnimationsBinding.ProcessKeyframes(realm, args[0]));
        return JsValue.Undefined;
    }

    // Overloads: (KeyframeEffect source) with one argument, otherwise
    // (Element? target, object? keyframes, optional options).
    private static partial Func<KeyframeEffect> ConstructKeyframeEffect(JsRealm realm, JsValue[] args)
    {
        IdlMarshal.RequireArguments(realm, args, 1, "KeyframeEffect", "constructor");
        if (args.Length == 1)
        {
            var source = IdlMarshal.ToInterface<KeyframeEffect>(realm, args[0], "KeyframeEffect");
            return () => new KeyframeEffect(source);
        }

        var target = IdlMarshal.ToNullableInterface<Element>(realm, args[0], "Element");
        var keyframes = WebAnimationsBinding.ProcessKeyframes(realm, args[1]);
        var (timing, composite, pseudoElement, _) = WebAnimationsBinding.ReadEffectOptions(realm, IdlMarshal.Argument(args, 2));
        return () => new KeyframeEffect(target, keyframes, timing) { Composite = composite, PseudoElement = pseudoElement };
    }

    private static partial JsValue GetAnimationEffect(JsRealm realm, WebAnimation self, JsObject wrapper) =>
        IdlInterfaces.Wrap(realm, self.Effect);

    private static partial void SetAnimationEffect(JsRealm realm, WebAnimation self, JsObject wrapper, JsValue value) =>
        self.SetEffect(IdlMarshal.ToNullableInterface<AnimationEffect>(realm, value, "AnimationEffect"));

    private static partial JsValue GetAnimationTimeline(JsRealm realm, WebAnimation self, JsObject wrapper) =>
        IdlInterfaces.Wrap(realm, self.Timeline);

    private static partial void SetAnimationTimeline(JsRealm realm, WebAnimation self, JsObject wrapper, JsValue value) =>
        self.SetTimeline(IdlMarshal.ToNullableInterface<WebTimeline>(realm, value, "AnimationTimeline"));

    private static partial JsValue GetAnimationStartTime(JsRealm realm, WebAnimation self, JsObject wrapper)
    {
        WebAnimationsBinding.FlushStyleFor(realm, self);
        return WebAnimationsBinding.Nullable(self.StartTime);
    }

    private static partial void SetAnimationStartTime(JsRealm realm, WebAnimation self, JsObject wrapper, JsValue value) =>
        self.SetStartTime(WebAnimationsBinding.ToNullableDouble(realm, value));

    private static partial JsValue GetAnimationCurrentTime(JsRealm realm, WebAnimation self, JsObject wrapper)
    {
        WebAnimationsBinding.FlushStyleFor(realm, self);
        return WebAnimationsBinding.Nullable(self.CurrentTime);
    }

    private static partial JsValue AnimationPlayState(JsRealm realm, WebAnimation self, JsObject wrapper)
    {
        WebAnimationsBinding.FlushStyleFor(realm, self);
        return JsValue.String(self.PlayState switch
        {
            Starling.Css.WebAnimations.AnimationPlayState.Running => "running",
            Starling.Css.WebAnimations.AnimationPlayState.Paused => "paused",
            Starling.Css.WebAnimations.AnimationPlayState.Finished => "finished",
            _ => "idle",
        });
    }

    private static partial JsValue AnimationPending(JsRealm realm, WebAnimation self, JsObject wrapper)
    {
        WebAnimationsBinding.FlushStyleFor(realm, self);
        return JsValue.Boolean(self.Pending);
    }

    private static partial void SetAnimationCurrentTime(JsRealm realm, WebAnimation self, JsObject wrapper, JsValue value)
    {
        if (!self.TrySetCurrentTime(WebAnimationsBinding.ToNullableDouble(realm, value)))
        {
            throw new JsThrow(realm.NewTypeError("Cannot set the current time of a playing animation to null."));
        }
    }

    private static partial JsValue GetAnimationPlaybackRate(JsRealm realm, WebAnimation self, JsObject wrapper) =>
        JsValue.Number(self.PlaybackRate);

    private static partial void SetAnimationPlaybackRate(JsRealm realm, WebAnimation self, JsObject wrapper, JsValue value) =>
        self.SetPlaybackRate(IdlMarshal.ToDouble(realm, value));

    private static partial JsValue AnimationReady(JsRealm realm, WebAnimation self, JsObject wrapper)
    {
        WebAnimationsBinding.FlushStyleFor(realm, self);
        return WebAnimationsBinding.Promise(realm, self.Ready, wrapper);
    }

    private static partial JsValue AnimationFinished(JsRealm realm, WebAnimation self, JsObject wrapper)
    {
        WebAnimationsBinding.FlushStyleFor(realm, self);
        return WebAnimationsBinding.Promise(realm, self.Finished, wrapper);
    }

    private static partial JsValue AnimationCommitStyles(JsRealm realm, WebAnimation self, JsObject wrapper)
    {
        WebAnimationsBinding.CommitStyles(realm, self);
        return JsValue.Undefined;
    }

    private static partial JsValue AnimationOverallProgress(JsRealm realm, WebAnimation self, JsObject wrapper) =>
        WebAnimationsBinding.Nullable(self.OverallProgress);

    private static partial Func<WebAnimation> ConstructAnimation(JsRealm realm, JsValue[] args)
    {
        var effectValue = IdlMarshal.Argument(args, 0);
        var effect = IdlMarshal.ToNullableInterface<AnimationEffect>(realm, effectValue, "AnimationEffect");
        var timelineValue = IdlMarshal.Argument(args, 1);
        var home = CssAnimationTimeline.For(WindowBinding.AssociatedDocument(realm)).Document;
        var timeline = timelineValue.IsUndefined
            ? home.Timeline
            : IdlMarshal.ToNullableInterface<WebTimeline>(realm, timelineValue, "AnimationTimeline");
        return () => new WebAnimation(home, effect, timeline);
    }

    private static partial JsValue DocumentTimeline(JsRealm realm, Document self, JsObject wrapper) =>
        IdlInterfaces.Wrap(realm, CssAnimationTimeline.For(self).Document.Timeline);

    private static partial JsValue ShadowRootGetAnimations(JsRealm realm, ShadowRoot self, JsObject wrapper) =>
        WebAnimationsBinding.GetTreeAnimations(realm, self);

    private static DocumentAnimations Home(JsRealm realm, WebTimeline timeline) =>
        timeline.Document ?? CssAnimationTimeline.For(WindowBinding.AssociatedDocument(realm)).Document;
}
