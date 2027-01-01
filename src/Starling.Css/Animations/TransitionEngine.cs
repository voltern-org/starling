using Starling.Css.Properties;
using Starling.Css.Values;
using Starling.Css.WebAnimations;
using Starling.Dom;

namespace Starling.Css.Animations;

/// <summary>
/// Runtime side of CSS Transitions 1. Owns the active transition table
/// (per element + property) and produces a "current effective value" that
/// the cascade layers above the computed value while a transition is in
/// flight.
/// <para>
/// Lifecycle: the cascade calls <see cref="OnValueChanged"/> for each
/// property whose computed value changed on an element. If the property is
/// listed in <c>transition-property</c> (or covered by <c>all</c>), a new
/// <see cref="CssTransition"/> replaces any prior one for that
/// (element, property) tuple. Each transition is a Web Animations object in
/// the document's <see cref="DocumentAnimations"/>, so script can pause,
/// seek or cancel it. <see cref="Tick"/> advances the document clock and
/// retires finished and canceled transitions.
/// </para>
/// <para>
/// The engine is single-threaded and not thread-safe; pages own their own
/// cascade thread and transition-engine instance.
/// </para>
/// </summary>
public sealed class TransitionEngine
{
    private readonly Dictionary<(Element, AnimatedProperty), Entry> _active
        = new(ActiveKeyComparer.Instance);

    // _active's properties by element, so a per-element query does not scan
    // every running transition.
    private readonly Dictionary<Element, List<AnimatedProperty>> _byElement = new(ReferenceEqualityComparer.Instance);

    // Pending transition DOM-event facts (transitionrun / transitionstart /
    // transitionend / transitioncancel) recorded as transitions are created,
    // replaced and completed. The embedder drains these after the frame's
    // style pass and dispatches real DOM events at a safe point — never
    // synchronously from inside the style/compose path, because listeners
    // mutate the DOM.
    private readonly List<AnimationEventRecord> _pendingEvents = new();

    public TransitionEngine()
        : this(new DocumentAnimations())
    {
    }

    /// <summary>An engine whose transitions live in <paramref name="document"/>.</summary>
    public TransitionEngine(DocumentAnimations document)
    {
        ArgumentNullException.ThrowIfNull(document);
        Document = document;
    }

    /// <summary>The document animation state that holds every transition.</summary>
    public DocumentAnimations Document { get; }

    private sealed class Entry(CssTransition transition, CssValue reversingAdjustedStart, double shorteningFactor)
    {
        public CssTransition Transition { get; } = transition;
        public CssValue ReversingAdjustedStart { get; } = reversingAdjustedStart;
        public double ShorteningFactor { get; } = shorteningFactor;
        public ShadowRoot? FromScope { get; init; }
        public ShadowRoot? ToScope { get; init; }
        public ShadowRoot? ReversingScope { get; init; }

        // A tree-scoped name is discrete. Its reference changes at
        // the same eased progress as the selected endpoint.
        public ShadowRoot? CurrentScope => ReferenceEquals(FromScope, ToScope)
            || Transition.Effect?.ComputedTiming.Progress is not >= 0.5 ? FromScope : ToScope;

        // True once transitionstart was queued (the playback head entered
        // the active phase).
        public bool StartEventFired;
    }

    /// <summary>
    /// Current clock in milliseconds — the engine's notion of "now". Tests
    /// advance this directly via <see cref="Tick"/>.
    /// </summary>
    public double NowMs => Document.Now;

    /// <summary>Number of running transitions; primarily exposed for tests / diagnostics.</summary>
    public int ActiveCount => _active.Count;

    /// <summary>The elements with at least one running transition. Incremental
    /// layout marks these dirty every frame — a transition changes their computed
    /// style off the clock, with no DOM mutation to record.</summary>
    public IEnumerable<Element> ActiveElements
    {
        get
        {
            foreach (var element in _byElement.Keys)
            {
                yield return element;
            }
        }
    }

    /// <summary>The running transition of <paramref name="property"/> on
    /// <paramref name="element"/>, or null.</summary>
    public CssTransition? GetTransition(Element element, AnimatedProperty property)
        => _active.TryGetValue((element, property), out var entry) ? entry.Transition : null;

    internal ShadowRoot? CurrentScope(Element element, AnimatedProperty property)
        => _active.TryGetValue((element, property), out var entry) ? entry.CurrentScope : null;

    /// <summary>
    /// Reports that <paramref name="property"/> changed from
    /// <paramref name="previousValue"/>, its value in the before-change style,
    /// to <paramref name="newValue"/>. Starts a transition when the matching
    /// <c>transition-*</c> layer read from <paramref name="readProperty"/> has a
    /// positive combined duration and the values interpolate. Otherwise the new
    /// value applies at once and any transition in flight for the property is
    /// canceled. A transition in flight supplies the start value in place of
    /// <paramref name="previousValue"/>.
    /// </summary>
    public void OnValueChanged(
        Element element,
        AnimatedProperty property,
        CssValue previousValue,
        CssValue newValue,
        Func<PropertyId, CssValue?> readProperty)
        => ApplyChange(element, property, previousValue, newValue, readProperty, resolve: null);

    internal void ApplyChange(
        Element element,
        AnimatedProperty property,
        CssValue previousValue,
        CssValue newValue,
        Func<PropertyId, CssValue?> readProperty,
        Func<CssValue, CssValue?>? resolve,
        ShadowRoot? fromScope = null,
        ShadowRoot? toScope = null)
    {
        if (ReferenceEquals(fromScope, toScope) && CssValueEquality.DeepEquals(previousValue, newValue))
        {
            return;
        }

        var key = (element, property);
        _active.TryGetValue(key, out var prior);
        var fromValue = prior is null ? previousValue : Sample(prior.Transition, resolve) ?? previousValue;
        if (prior is not null)
        {
            fromScope = prior.CurrentScope;
        }

        if (!TryReadLayer(property, readProperty, out var layer)
            || (!layer.AllowDiscrete && !Interpolator.CanInterpolate(property,
                resolve?.Invoke(fromValue) ?? fromValue, resolve?.Invoke(newValue) ?? newValue)))
        {
            if (prior is not null)
            {
                // It leaves the set of running transitions early, so
                // transitioncancel fires (CSS Transitions 2).
                Cancel(key, prior);
            }
            return;
        }

        var reversingAdjustedStart = fromValue;
        var reversingScope = fromScope;
        var shorteningFactor = 1.0;
        if (prior is not null)
        {
            // The live host re-runs the cascade every animation frame, so the
            // same target arrives repeatedly. Restarting would reset the start
            // time and the transition would never settle.
            if (ReferenceEquals(prior.ToScope, toScope) && CssValueEquality.DeepEquals(prior.Transition.To, newValue))
            {
                return;
            }

            if (ReferenceEquals(fromScope, toScope) && CssValueEquality.DeepEquals(fromValue, newValue))
            {
                Cancel(key, prior);
                return;
            }

            // CSS Transitions 1 §3 measures successive reversals against the
            // full distance, not just the last shortened segment.
            if (ReferenceEquals(prior.ReversingScope, toScope) && CssValueEquality.DeepEquals(prior.ReversingAdjustedStart, newValue)
                && prior.Transition.Effect?.ComputedTiming.Progress is { } progress)
            {
                reversingAdjustedStart = prior.Transition.To;
                reversingScope = prior.ToScope;
                shorteningFactor = Math.Min(1, Math.Abs(progress * prior.ShorteningFactor + (1 - prior.ShorteningFactor)));
            }

            Cancel(key, prior);
        }

        var delay = layer.DelayMs < 0 ? layer.DelayMs * shorteningFactor : layer.DelayMs;
        var transition = new CssTransition(
            Document, element, property, fromValue, newValue, layer.DurationMs * shorteningFactor, delay, layer.TimingFunction);
        var created = new Entry(transition, reversingAdjustedStart, shorteningFactor)
        {
            FromScope = fromScope,
            ToScope = toScope,
            ReversingScope = reversingScope,
        };
        Add(key, created);
        // transitionrun fires when the transition is created — the start of
        // its delay phase (CSS Transitions 2 §events). transitionstart waits
        // for the active phase and is queued by Tick.
        QueueEvent(AnimationEventKind.TransitionRun, created.Transition);
    }

    /// <summary>
    /// Returns the current sample of the transition in flight for the
    /// (element, property) pair, or null when none is in flight and the
    /// cascaded value applies.
    /// </summary>
    public CssValue? GetEffective(Element element, AnimatedProperty property)
        => GetEffective(element, property, resolve: null);

    internal CssValue? GetEffective(Element element, AnimatedProperty property, Func<CssValue, CssValue?>? resolve)
    {
        var key = (element, property);
        return _active.TryGetValue(key, out var t) ? Sample(t.Transition, resolve) : null;
    }

    /// <summary>
    /// Advance the document clock to <paramref name="nowMs"/> on the host's
    /// scale and retire the transitions that finished or that script
    /// canceled. Returns the number of transitions completed during this tick
    /// — non-zero means the host should request a re-paint.
    /// </summary>
    public int Tick(double nowMs)
    {
        Document.AdvanceClock(FrameClockSource.Host, nowMs);
        Document.UpdateAnimations();
        return Update();
    }

    /// <summary>Retires finished and canceled transitions at the document's
    /// current time and queues their event facts.</summary>
    internal int Update()
    {
        if (_active.Count == 0)
        {
            return 0;
        }

        var completed = 0;
        List<(Element, AnimatedProperty)>? toRemove = null;
        foreach (var (key, entry) in _active)
        {
            var transition = entry.Transition;
            var state = transition.PlayState;
            if (state == WebAnimations.AnimationPlayState.Idle)
            {
                QueueEvent(AnimationEventKind.TransitionCancel, transition);
                (toRemove ??= []).Add(key);
                continue;
            }

            if (!entry.StartEventFired && transition.CurrentTime >= transition.Effect!.Timing.Delay)
            {
                // The playback head entered the active phase: transitionstart
                // (CSS Transitions 2 §events). A tick that jumps straight past
                // the end still queues start first, then end below — in order.
                entry.StartEventFired = true;
                QueueEvent(AnimationEventKind.TransitionStart, transition);
            }

            if (state == WebAnimations.AnimationPlayState.Finished && transition.PlaybackRate > 0)
            {
                if (transition.Property is AnimatedProperty.Standard { Id: PropertyId.Overlay } && transition.OwningElement is { } owner)
                {
                    owner.SetRenderedInTopLayer(transition.To is CssKeyword { Name: "auto" });
                }

                completed++;
                QueueEvent(AnimationEventKind.TransitionEnd, transition);
                (toRemove ??= []).Add(key);
            }
        }

        if (toRemove is not null)
        {
            foreach (var k in toRemove)
            {
                Remove(k);
            }
        }

        return completed;
    }

    /// <summary>
    /// Enumerate the properties that currently have a running transition
    /// for <paramref name="element"/>.
    /// </summary>
    public IReadOnlyList<AnimatedProperty> ActiveProperties(Element element)
        => _byElement.TryGetValue(element, out var properties) ? properties : [];

    /// <summary>True when <paramref name="element"/> has a running transition.</summary>
    public bool HasActiveTransition(Element element) => _byElement.ContainsKey(element);

    // CSS Transitions 1 §3: removing a property from the list cancels a
    // running transition even if its endpoint did not change. A duration
    // change alone leaves it running.
    internal void CancelUnmatched(Element element, CssValue declared)
    {
        if (!_byElement.TryGetValue(element, out var properties))
        {
            return;
        }

        for (var i = 0; i < properties.Count;)
        {
            var property = properties[i];
            if (MatchingLayerIndex(property, declared) >= 0)
            {
                i++;
                continue;
            }

            // Cancel removes this item and shifts the next one into place.
            var key = (element, property);
            Cancel(key, _active[key]);
        }
    }

    /// <summary>True when a running transition still advances: playing, not
    /// paused or finished.</summary>
    public bool HasInFlight
    {
        get
        {
            foreach (var entry in _active.Values)
            {
                if (entry.Transition.Pending || entry.Transition.PlayState == WebAnimations.AnimationPlayState.Running)
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>
    /// True when at least one running transition on <paramref name="element"/>
    /// targets a layout-affecting property, so incremental layout must recompute
    /// the element. False when every transitioned property is paint- or
    /// composite-only (transform, opacity, color, …) — those need only a repaint.
    /// Conservatively true when no recognised property is in flight.
    /// </summary>
    public bool HasLayoutAffectingProperty(Element element)
    {
        if (!_byElement.TryGetValue(element, out var properties))
        {
            return true;
        }

        foreach (var property in properties)
        {
            if (property.AffectsLayout)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Cancel every running transition for <paramref name="element"/>.
    /// Called by the host when an element is detached so we don't leak
    /// Element references through the dictionary.
    /// </summary>
    public void Forget(Element element)
    {
        if (!_byElement.TryGetValue(element, out var properties))
        {
            return;
        }

        foreach (var property in properties.ToArray())
        {
            // Destroyed before completing — transitioncancel, not transitionend.
            Cancel((element, property), _active[(element, property)]);
        }
    }

    /// <summary>Reset the engine to an empty state — primarily for tests.</summary>
    public void Reset()
    {
        foreach (var entry in _active.Values)
        {
            entry.Transition.Cancel();
        }

        _active.Clear();
        _byElement.Clear();
        _pendingEvents.Clear();
    }

    /// <summary>True when the engine queued transition DOM-event facts not yet drained.</summary>
    public bool HasPendingEvents => _pendingEvents.Count > 0;

    /// <summary>Move all pending transition DOM-event facts into
    /// <paramref name="into"/> (appended in fire order) and clear the queue.
    /// The embedder calls this after the frame's style pass and dispatches the
    /// corresponding DOM events (see <see cref="AnimationEventDispatcher"/>).</summary>
    public void DrainPendingEvents(List<AnimationEventRecord> into)
    {
        ArgumentNullException.ThrowIfNull(into);
        if (_pendingEvents.Count == 0)
        {
            return;
        }

        into.AddRange(_pendingEvents);
        _pendingEvents.Clear();
    }

    private void Cancel((Element, AnimatedProperty) key, Entry entry)
    {
        QueueEvent(AnimationEventKind.TransitionCancel, entry.Transition);
        Remove(key);
        entry.Transition.Cancel();
    }

    private void Add((Element Element, AnimatedProperty Property) key, Entry entry)
    {
        if (_active.TryAdd(key, entry))
        {
            if (!_byElement.TryGetValue(key.Element, out var properties))
            {
                _byElement[key.Element] = properties = [];
            }

            properties.Add(key.Property);
        }
        else
        {
            _active[key] = entry;
        }
    }

    private void Remove((Element Element, AnimatedProperty Property) key)
    {
        if (_active.Remove(key) && _byElement.TryGetValue(key.Element, out var properties))
        {
            properties.Remove(key.Property);
            if (properties.Count == 0)
            {
                _byElement.Remove(key.Element);
            }
        }
    }

    /// <summary>Queue one transition DOM-event fact for <paramref name="t"/>.
    /// elapsedTime follows CSS Transitions 2: seconds, excluding the delay
    /// phase — zero for run/start unless the delay is negative, the full
    /// duration for end, and the time spent in the active phase for cancel.</summary>
    private void QueueEvent(AnimationEventKind kind, CssTransition t)
    {
        var timing = t.Effect!.Timing;
        var duration = timing.IterationDurationMs;
        var elapsedMs = kind switch
        {
            AnimationEventKind.TransitionRun or AnimationEventKind.TransitionStart
                => Math.Min(Math.Max(-timing.Delay, 0), duration),
            AnimationEventKind.TransitionEnd => duration,
            _ => Math.Min(Math.Max((t.CurrentTime ?? 0) - timing.Delay, 0), duration),
        };
        _pendingEvents.Add(new AnimationEventRecord(
            t.OwningElement!, kind, t.TransitionProperty, elapsedMs / 1000.0) { Animation = t });
    }

    private static CssValue? Sample(CssTransition t, Func<CssValue, CssValue?>? resolve)
        => t.Effect is KeyframeEffect effect ? effect.Sample(t.Property, underlying: null, resolve) : null;

    private readonly record struct TransitionLayer(double DurationMs, double DelayMs, TimingFunction TimingFunction, bool AllowDiscrete);

    // CSS Transitions 2 §2.5 allows discrete pairs, including discrete
    // fallbacks on continuous properties. Non-animatable properties stay out.
    private static bool Transitionable(PropertyId id) => id is not (
        PropertyId.TransitionProperty or PropertyId.TransitionDuration or PropertyId.TransitionTimingFunction
        or PropertyId.TransitionDelay or PropertyId.TransitionBehavior or PropertyId.AnimationName
        or PropertyId.AnimationDuration or PropertyId.AnimationTimingFunction or PropertyId.AnimationDelay
        or PropertyId.AnimationIterationCount or PropertyId.AnimationDirection or PropertyId.AnimationFillMode
        or PropertyId.AnimationPlayState or PropertyId.AnimationComposition or PropertyId.AnimationTimeline
        or PropertyId.AnimationRangeStart or PropertyId.AnimationRangeEnd or PropertyId.ScrollTimelineName
        or PropertyId.ScrollTimelineAxis or PropertyId.ViewTimelineName or PropertyId.ViewTimelineAxis
        or PropertyId.ViewTimelineInset or PropertyId.TimelineScope or PropertyId.Direction or PropertyId.WritingMode
        or PropertyId.TextOrientation or PropertyId.UnicodeBidi or PropertyId.WillChange or PropertyId.Contain
        or PropertyId.Container or PropertyId.ContainerType or PropertyId.ContainerName or PropertyId.InterpolateSize);

    private static readonly PropertyId[] WithDiscrete = Array.FindAll(Enum.GetValues<PropertyId>(), Transitionable);

    internal static IReadOnlyList<PropertyId> Candidates(CssValue before, CssValue after)
        => AnyDiscrete(after) || AnyDiscrete(before) ? WithDiscrete : Interpolator.AnimatableProperties;

    private static bool AnyDiscrete(CssValue value)
    {
        if (value is CssValueList list)
        {
            foreach (var item in list.Values)
            {
                if (item is CssKeyword { Name: "allow-discrete" })
                {
                    return true;
                }
            }
        }

        return value is CssKeyword { Name: "allow-discrete" };
    }

    /// <summary>
    /// Finds the timing that applies to <paramref name="property"/>: the last
    /// <c>transition-property</c> entry that names it or is <c>all</c>, paired
    /// with the duration, delay and timing function at the same position. A
    /// shorter list repeats (CSS Transitions 1 §2.1). False when no entry
    /// matches or the combined duration is not positive.
    /// </summary>
    private static bool TryReadLayer(
        AnimatedProperty property, Func<PropertyId, CssValue?> readProperty, out TransitionLayer layer)
    {
        layer = default;
        if (property is AnimatedProperty.Standard { Id: var id } && !Transitionable(id))
        {
            return false;
        }

        var index = MatchingLayerIndex(property, readProperty(PropertyId.TransitionProperty));
        if (index < 0)
        {
            return false;
        }

        var duration = Math.Max(ReadTimeMs(LayerValue(readProperty(PropertyId.TransitionDuration), index), 0), 0);
        var delay = ReadTimeMs(LayerValue(readProperty(PropertyId.TransitionDelay), index), 0);
        if (duration + delay <= 0)
        {
            return false;
        }

        layer = new TransitionLayer(
            duration,
            delay,
            TimingFunction.FromCss(LayerValue(readProperty(PropertyId.TransitionTimingFunction), index)),
            LayerValue(readProperty(PropertyId.TransitionBehavior), index) is CssKeyword { Name: "allow-discrete" });
        return true;
    }

    private static int MatchingLayerIndex(AnimatedProperty property, CssValue? declared)
    {
        switch (declared)
        {
            case CssKeyword keyword:
                return Names(keyword, property) ? 0 : -1;
            case CssValueList list:
                var match = -1;
                var index = 0;
                foreach (var value in list.Values)
                {
                    if (IsListSeparator(value))
                    {
                        continue;
                    }

                    if (value is CssKeyword item && Names(item, property))
                    {
                        match = index;
                    }

                    index++;
                }
                return match;
            default:
                // An absent transition-property has its initial value, `all`.
                return property is AnimatedProperty.Standard { Id: PropertyId.Overlay } ? -1 : 0;
        }
    }

    // A standard name matches ASCII case-insensitively and a custom property
    // name case-sensitively (CSS Values 4 §4.2).
    private static bool Names(CssKeyword keyword, AnimatedProperty property) => property switch
    {
        // CSS Position 4 §3.4: transition-property: all does not include overlay.
        _ when keyword.Name.Equals("all", StringComparison.Ordinal) => property is not AnimatedProperty.Standard { Id: PropertyId.Overlay },
        AnimatedProperty.Custom custom => keyword.Ident.Equals(custom.Name, StringComparison.Ordinal),
        AnimatedProperty.Standard standard => NamesStandard(PropertyRegistry.Unalias(keyword.Name), standard),
        _ => false,
    };

    private static bool NamesStandard(string name, AnimatedProperty.Standard property)
        => name.Equals(property.Name, StringComparison.Ordinal)
            || (PropertyRegistry.TryGetLonghands(name, out var longhands) && longhands.Contains(property.Id));

    private static CssValue? LayerValue(CssValue? value, int index)
    {
        if (value is not CssValueList list)
        {
            return value;
        }

        var count = 0;
        foreach (var item in list.Values)
        {
            if (!IsListSeparator(item))
            {
                count++;
            }
        }

        if (count == 0)
        {
            return null;
        }

        var wanted = index % count;
        foreach (var item in list.Values)
        {
            if (IsListSeparator(item))
            {
                continue;
            }

            if (wanted-- == 0)
            {
                return item;
            }
        }

        return null;
    }

    // The value parser keeps a top-level comma as an empty-name keyword.
    private static bool IsListSeparator(CssValue value) => value is CssKeyword { Name: "" };

    private static double ReadTimeMs(CssValue? value, double fallback)
    {
        return value switch
        {
            CssTime t => t.InSeconds * 1000.0,
            CssDimension d when d.Unit == "s" => d.Value * 1000.0,
            CssDimension d when d.Unit == "ms" => d.Value,
            CssNumber n => n.Value, // bare numbers are interpreted as ms — lenient
            _ => fallback,
        };
    }

    private sealed class ActiveKeyComparer : IEqualityComparer<(Element, AnimatedProperty)>
    {
        public static readonly ActiveKeyComparer Instance = new();
        public bool Equals((Element, AnimatedProperty) x, (Element, AnimatedProperty) y)
            => ReferenceEquals(x.Item1, y.Item1) && x.Item2.Equals(y.Item2);
        public int GetHashCode((Element, AnimatedProperty) obj)
            => HashCode.Combine(System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(obj.Item1), obj.Item2);
    }
}
