// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Animations;
using Starling.Css.Properties;
using Starling.Css.Values;
using Starling.Dom;

namespace Starling.Css.WebAnimations;

/// <summary>Which clock advanced a document's animation time.</summary>
public enum FrameClockSource
{
    /// <summary>The host's frame time, passed when it paints a frame.</summary>
    Host,

    /// <summary>The page's event loop, whose frame time
    /// <c>requestAnimationFrame</c> callbacks receive.</summary>
    Script,
}

/// <summary>
/// The animation state of one document: its frame clock, its default
/// <see cref="DocumentTimeline"/>, the animations that need frame updates,
/// an index of animations by target, and the pending animation event queue
/// (Web Animations 1 §4.4.18). The frame step is <see cref="UpdateAnimations"/>,
/// then a microtask checkpoint, then <see cref="DispatchPendingEvents"/>.
/// </summary>
/// <remarks>
/// A page with a script session advances the clock from its event loop, so
/// the timeline's time equals the timestamp <c>requestAnimationFrame</c>
/// callbacks receive. A host that paints frames without an event loop
/// advances it with its own frame times.
/// </remarks>
public sealed class DocumentAnimations
{
    private readonly List<WebAnimation> _tracked = [];
    private readonly HashSet<WebAnimation> _trackedSet = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<Element, List<WebAnimation>> _byTarget = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<WebAnimation, Element> _indexedTarget = new(ReferenceEqualityComparer.Instance);
    private readonly List<AnimationPlaybackEventRecord> _pendingEvents = [];
    private readonly Queue<Action> _microtasks = new();
    private long _sequence;
    private FrameClockSource? _clockSource;
    private double _clockOffset;

    public DocumentAnimations()
    {
        Timeline = new DocumentTimeline(this, originTime: 0);
    }

    /// <summary>The document's default timeline (<c>document.timeline</c>).</summary>
    public DocumentTimeline Timeline { get; }

    /// <summary>The document's frame time in milliseconds after its time origin.</summary>
    public double Now { get; private set; }

    /// <summary>Advances on every animation state change, so a host knows to
    /// repaint even when no DOM changed.</summary>
    public int ChangeVersion { get; private set; }

    /// <summary>Queues a microtask on the page's event loop. Without one,
    /// microtasks wait for <see cref="RunMicrotasks"/>.</summary>
    public Action<Action>? MicrotaskQueue { get; set; }

    /// <summary>Queues a task on the page's event loop. Without one, tasks run
    /// with the queued microtasks.</summary>
    public Action<Action>? TaskQueue { get; set; }

    /// <summary>Dispatches a playback event at the script object of its
    /// animation. Without a dispatcher, events are dropped.</summary>
    public Action<AnimationPlaybackEventRecord>? EventDispatcher { get; set; }

    /// <summary>Runs a frame step in the page's script context, which ends
    /// with a microtask checkpoint. Without one, steps run directly.</summary>
    public Action<Action>? ScriptScope { get; set; }

    internal void RunInScriptScope(Action step)
    {
        if (ScriptScope is { } scope)
        {
            scope(step);
        }
        else
        {
            step();
        }
    }

    /// <summary>Moves the clock to <paramref name="time"/> on
    /// <paramref name="source"/>'s scale. The clock never moves backwards.
    /// When the source changes, the clock keeps the new source's time if that
    /// is ahead, and otherwise continues from its current time.</summary>
    public void AdvanceClock(FrameClockSource source, double time)
    {
        if (_clockSource != source)
        {
            _clockOffset = time >= Now ? 0 : Now - time;
            _clockSource = source;
        }

        var next = time + _clockOffset;
        if (next > Now)
        {
            Now = next;
        }
    }

    internal long NextSequence() => ++_sequence;

    /// <summary>Web Animations 1 "update animations and send events", steps
    /// before the microtask checkpoint: completes pending play and pause
    /// tasks, updates every finished state, and removes replaced animations.</summary>
    public void UpdateAnimations()
    {
        var snapshot = _tracked.ToArray();
        foreach (var animation in snapshot)
        {
            if (!animation.TryCompletePendingTask())
            {
                animation.Tick();
            }
        }

        RemoveReplacedAnimations();
        foreach (var animation in snapshot)
        {
            OnAnimationChanged(animation, countsAsChange: false);
        }
    }

    /// <summary>Runs the microtasks queued while no <see cref="MicrotaskQueue"/> was set.</summary>
    public void RunMicrotasks()
    {
        while (_microtasks.TryDequeue(out var task))
        {
            task();
        }
    }

    /// <summary>Dispatches the pending animation events, earliest scheduled
    /// time first, unresolved times before resolved ones.</summary>
    public void DispatchPendingEvents()
    {
        if (_pendingEvents.Count == 0)
        {
            return;
        }

        var events = _pendingEvents
            .Select((record, index) => (record, index))
            .OrderBy(pair => pair.record.ScheduledTime is null ? 0 : 1)
            .ThenBy(pair => pair.record.ScheduledTime ?? 0)
            .ThenBy(pair => pair.index)
            .Select(pair => pair.record)
            .ToList();
        _pendingEvents.Clear();
        foreach (var record in events)
        {
            DispatchPlaybackEvent(record);
        }
    }

    /// <summary>True when an animation still changes what paints as time passes.</summary>
    public bool HasRunningAnimations(Func<WebAnimation, bool> include)
    {
        ArgumentNullException.ThrowIfNull(include);
        foreach (var animation in _tracked)
        {
            if (include(animation) && (animation.Pending || animation.PlayState == AnimationPlayState.Running))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The elements that the effects of tracked animations target.</summary>
    public IEnumerable<Element> Targets => _byTarget.Keys;

    /// <summary>The tracked animations whose effect targets <paramref name="element"/>,
    /// in composite order.</summary>
    public IReadOnlyList<WebAnimation> AnimationsTargeting(Element element)
    {
        ArgumentNullException.ThrowIfNull(element);
        if (!_byTarget.TryGetValue(element, out var list))
        {
            return [];
        }

        var sorted = list.ToArray();
        Array.Sort(sorted, CompositeOrder.Instance);
        return sorted;
    }

    /// <summary>
    /// Composites the effects of the script animations and CSS animations
    /// that target <paramref name="element"/>, or its
    /// <paramref name="pseudoElement"/> (a two-colon selector) when given, over
    /// <paramref name="underlying"/>, in composite order. Returns null when
    /// none sets <paramref name="property"/>. CSS transitions are left out:
    /// they apply at the transition origin.
    /// </summary>
    public CssValue? Sample(Element element, string? pseudoElement, AnimatedProperty property, CssValue? underlying, Func<CssValue, CssValue?>? resolve)
        => Sample(element, pseudoElement, property, underlying, resolve, out _);

    internal CssValue? Sample(Element element, string? pseudoElement, AnimatedProperty property, CssValue? underlying,
        Func<CssValue, CssValue?>? resolve, out CssAnimationEffect? source)
    {
        source = null;
        if (!_byTarget.TryGetValue(element, out var list))
        {
            return null;
        }

        CssValue? result = null;
        var current = underlying;
        // One animation needs no composite-order sort, nor the copy it sorts.
        foreach (var animation in list.Count == 1 ? list : AnimationsTargeting(element))
        {
            if (animation is CssTransition || animation.Effect is not KeyframeEffect effect || effect.PseudoElement != pseudoElement)
            {
                continue;
            }

            if (effect.Sample(property, current, resolve) is { } value)
            {
                source = effect as CssAnimationEffect;
                result = value;
                if (current is not null)
                {
                    current = value;
                }
            }
        }

        return result;
    }

    /// <summary>
    /// Web Animations 1 <c>commitStyles()</c> step: the value of
    /// <paramref name="property"/> on <paramref name="element"/> from the
    /// effect stack up to and including <paramref name="last"/>, composited
    /// over <paramref name="underlying"/>. A removed <paramref name="last"/>
    /// still contributes. Returns null when no effect in that stack sets it.
    /// </summary>
    public CssValue? SampleThrough(WebAnimation last, Element element, AnimatedProperty property, CssValue? underlying, Func<CssValue, CssValue?>? resolve = null)
    {
        ArgumentNullException.ThrowIfNull(last);
        var stack = AnimationsTargeting(element).ToList();
        if (!stack.Contains(last) && last.Effect is KeyframeEffect { Target: { } target } && ReferenceEquals(target, element))
        {
            stack.Add(last);
            stack.Sort(CompositeOrder.Instance);
        }

        CssValue? result = null;
        var current = underlying;
        foreach (var animation in stack)
        {
            if (animation is not CssTransition && animation.Effect is KeyframeEffect { PseudoElement: null } effect
                && effect.Sample(property, current, resolve) is { } value)
            {
                result = current = value;
            }

            if (ReferenceEquals(animation, last))
            {
                break;
            }
        }

        return result;
    }

    /// <summary>The tracked animations whose effect targets <paramref name="element"/>, in no set order.</summary>
    internal IReadOnlyList<WebAnimation> AnimationsOf(Element element)
        => _byTarget.TryGetValue(element, out var list) ? list : [];

    /// <summary>True when an animation or transition targets <paramref name="element"/> or one of its pseudo-elements.</summary>
    public bool HasAnimations(Element element) => _byTarget.ContainsKey(element);

    /// <summary>
    /// The longhands that animations and transitions on <paramref name="element"/>
    /// target while their effects are current or in effect and not removed, or
    /// null when none. The element acts as if <c>will-change</c> named them
    /// (Web Animations 1 §5.7).
    /// </summary>
    internal PropertyId[]? WillChangeProperties(Element element)
    {
        if (!_byTarget.TryGetValue(element, out var list))
        {
            return null;
        }

        List<PropertyId>? found = null;
        foreach (var animation in list)
        {
            if (animation.ReplaceState == AnimationReplaceState.Removed
                || animation.Effect is not KeyframeEffect { PseudoElement: null } effect
                || !(effect.IsCurrent || effect.IsInEffect))
            {
                continue;
            }

            var properties = effect.TargetProperties();
            for (var i = 0; i < properties.Count; i++)
            {
                if (properties[i] is AnimatedProperty.Standard { Id: var id } && !(found ??= []).Contains(id))
                {
                    found.Add(id);
                }
            }
        }

        return found is null ? null : [.. found];
    }

    internal bool AnimatesProperty(Element element, AnimatedProperty property)
    {
        if (_byTarget.TryGetValue(element, out var animations))
        {
            foreach (var animation in animations)
            {
                if (animation is not CssTransition
                    && animation.Effect is KeyframeEffect { PseudoElement: null } effect
                    && effect.TargetProperties().Contains(property) && effect.IsInEffect)
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>Adds to <paramref name="into"/> the properties that
    /// <see cref="AnimatedProperties"/> yields, each once, without allocating.</summary>
    internal void CollectAnimatedProperties(Element element, string? pseudoElement, List<AnimatedProperty> into)
    {
        if (!_byTarget.TryGetValue(element, out var list))
        {
            return;
        }

        foreach (var animation in list)
        {
            if (animation is CssTransition || animation.Effect is not KeyframeEffect effect || effect.PseudoElement != pseudoElement)
            {
                continue;
            }

            var properties = effect.TargetProperties();
            for (var i = 0; i < properties.Count; i++)
            {
                if (!into.Contains(properties[i]))
                {
                    into.Add(properties[i]);
                }
            }
        }
    }

    /// <summary>The longhands that the effects of non-transition animations on
    /// <paramref name="element"/>, or on its <paramref name="pseudoElement"/>
    /// when given, set.</summary>
    public IEnumerable<AnimatedProperty> AnimatedProperties(Element element, string? pseudoElement)
    {
        if (!_byTarget.TryGetValue(element, out var list))
        {
            yield break;
        }

        var seen = new HashSet<AnimatedProperty>();
        foreach (var animation in list.ToArray())
        {
            if (animation is CssTransition || animation.Effect is not KeyframeEffect effect || effect.PseudoElement != pseudoElement)
            {
                continue;
            }

            foreach (var property in effect.TargetProperties())
            {
                if (seen.Add(property))
                {
                    yield return property;
                }
            }
        }
    }

    /// <summary>True when an animation or transition in effect on
    /// <paramref name="element"/> itself sets a custom property.</summary>
    public bool AnimatesCustomProperty(Element element)
    {
        if (!_byTarget.TryGetValue(element, out var list))
        {
            return false;
        }

        foreach (var animation in list)
        {
            if (animation.Effect is KeyframeEffect { PseudoElement: null, SetsCustomProperty: true, IsInEffect: true })
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>True when an animation in effect targets a pseudo-element of
    /// <paramref name="element"/>.</summary>
    public bool AnimatesPseudoElement(Element element)
    {
        if (!_byTarget.TryGetValue(element, out var list))
        {
            return false;
        }

        foreach (var animation in list)
        {
            if (animation.Effect is KeyframeEffect { PseudoElement: not null } effect && effect.IsInEffect)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// The relevant animations (Web Animations 1 §5.4.3) whose effect target,
    /// an element and an optional pseudo-element selector, is accepted by
    /// <paramref name="includeTarget"/>, in composite order. Removed
    /// animations are left out.
    /// </summary>
    public IReadOnlyList<WebAnimation> GetAnimations(Func<Element, string?, bool> includeTarget)
    {
        ArgumentNullException.ThrowIfNull(includeTarget);
        var result = new List<WebAnimation>();
        foreach (var animation in _tracked)
        {
            if (animation.Effect is KeyframeEffect { Target: { } target } effect
                && animation.ReplaceState != AnimationReplaceState.Removed
                && (effect.IsCurrent || effect.IsInEffect)
                && animation is not CssAnimation { HasKeyframes: false }
                && includeTarget(target, effect.PseudoElement))
            {
                result.Add(animation);
            }
        }

        result.Sort(CompositeOrder.Instance);
        return result;
    }

    internal void QueueMicrotask(Action task)
    {
        if (MicrotaskQueue is { } queue)
        {
            queue(task);
        }
        else
        {
            _microtasks.Enqueue(task);
        }
    }

    internal void QueueTask(Action task)
    {
        if (TaskQueue is { } queue)
        {
            queue(task);
        }
        else
        {
            QueueMicrotask(task);
        }
    }

    internal void QueuePlaybackEvent(AnimationPlaybackEventRecord record) => _pendingEvents.Add(record);

    internal void DispatchPlaybackEvent(AnimationPlaybackEventRecord record) => EventDispatcher?.Invoke(record);

    internal void OnAnimationChanged(WebAnimation animation) => OnAnimationChanged(animation, countsAsChange: true);

    private void OnAnimationChanged(WebAnimation animation, bool countsAsChange)
    {
        if (animation is CssAnimation css)
        {
            css.RegisterIfFree();
        }
        if (countsAsChange)
        {
            ChangeVersion++;
        }

        var tracked = NeedsTracking(animation);
        if (tracked && _trackedSet.Add(animation))
        {
            _tracked.Add(animation);
        }
        else if (!tracked && _trackedSet.Remove(animation))
        {
            _tracked.Remove(animation);
        }

        Element? target = tracked && animation.ReplaceState != AnimationReplaceState.Removed
            && animation.Effect is KeyframeEffect { Target: { } t } ? t : null;
        _indexedTarget.TryGetValue(animation, out var indexed);
        if (ReferenceEquals(indexed, target))
        {
            return;
        }

        if (indexed is not null)
        {
            var list = _byTarget[indexed];
            list.Remove(animation);
            if (list.Count == 0)
            {
                _byTarget.Remove(indexed);
            }

            _indexedTarget.Remove(animation);
        }

        if (target is not null)
        {
            if (!_byTarget.TryGetValue(target, out var list))
            {
                _byTarget[target] = list = [];
            }

            list.Add(animation);
            _indexedTarget[animation] = target;
        }
    }

    // A finished animation whose effect no longer applies needs no frame
    // updates until script changes it, and every change re-tracks it.
    private static bool NeedsTracking(WebAnimation animation) => animation.PlayState switch
    {
        AnimationPlayState.Idle => animation.Pending,
        AnimationPlayState.Finished => animation.Finished.State == AnimationPromiseState.Pending
            || (animation.Effect?.IsInEffect ?? false),
        _ => true,
    };

    // Web Animations 1 §5.5 "remove replaced animations".
    private void RemoveReplacedAnimations()
    {
        List<WebAnimation>? replaceable = null;
        foreach (var animation in _tracked)
        {
            if (animation.ReplaceState == AnimationReplaceState.Active
                && animation is not CssAnimation { OwningElement: not null } and not CssTransition { OwningElement: not null }
                && animation.PlayState == AnimationPlayState.Finished
                && animation.Timeline is DocumentTimeline
                && animation.Effect is KeyframeEffect { Target: not null } effect
                && effect.IsInEffect)
            {
                (replaceable ??= []).Add(animation);
            }
        }

        if (replaceable is null || replaceable.Count < 2)
        {
            return;
        }

        replaceable.Sort(CompositeOrder.Instance);
        var covered = new Dictionary<(Element, string?), HashSet<AnimatedProperty>>();
        var removed = new List<WebAnimation>();
        for (var i = replaceable.Count - 1; i >= 0; i--)
        {
            var animation = replaceable[i];
            var effect = (KeyframeEffect)animation.Effect!;
            var key = (effect.Target!, effect.PseudoElement);
            if (!covered.TryGetValue(key, out var properties))
            {
                covered[key] = properties = [];
            }

            var allCovered = true;
            var any = false;
            foreach (var property in effect.TargetProperties())
            {
                any = true;
                if (!properties.Contains(property))
                {
                    allCovered = false;
                }
            }

            if (any && allCovered)
            {
                removed.Add(animation);
            }

            properties.UnionWith(effect.TargetProperties());
        }

        for (var i = removed.Count - 1; i >= 0; i--)
        {
            removed[i].MarkRemoved();
        }
    }

    /// <summary>Web Animations 1 §5.4.2 animation composite order, with CSS
    /// transitions and then CSS animations first (CSS Transitions 2 §3.2,
    /// CSS Animations 2 §3.3).</summary>
    public sealed class CompositeOrder : IComparer<WebAnimation>
    {
        public static CompositeOrder Instance { get; } = new();

        public int Compare(WebAnimation? x, WebAnimation? y)
        {
            if (ReferenceEquals(x, y))
            {
                return 0;
            }

            if (x is null || y is null)
            {
                return x is null ? -1 : 1;
            }

            var rank = Rank(x).CompareTo(Rank(y));
            if (rank != 0)
            {
                return rank;
            }

            switch (x, y)
            {
                case (CssTransition { OwningElement: { } a }, CssTransition { OwningElement: { } b }):
                    {
                        var tree = TreeOrder(a, b);
                        return tree != 0 ? tree : x.Sequence.CompareTo(y.Sequence);
                    }

                case (CssAnimation { OwningElement: { } a } ca, CssAnimation { OwningElement: { } b } cb):
                    {
                        var tree = TreeOrder(a, b);
                        if (tree != 0)
                        {
                            return tree;
                        }
                        var pseudo = PseudoOrder(ca.OwningPseudoElement).CompareTo(PseudoOrder(cb.OwningPseudoElement));
                        return pseudo != 0 ? pseudo : ca.NameIndex.CompareTo(cb.NameIndex);
                    }

                default:
                    return x.Sequence.CompareTo(y.Sequence);
            }
        }

        // The owner, including its generated pseudo, determines order.
        // Script can change an effect's target independently.
        private static int PseudoOrder(string? selector) => selector switch
        {
            null => 0,
            "::marker" => 1,
            "::before" => 2,
            "::after" => 4,
            _ => 3,
        };

        private static int Rank(WebAnimation animation) => animation switch
        {
            CssTransition { OwningElement: not null } => 0,
            CssAnimation { OwningElement: not null } => 1,
            _ => 2,
        };

        private static int TreeOrder(Element a, Element b)
        {
            if (ReferenceEquals(a, b))
            {
                return 0;
            }

            // FOLLOWING (4): b comes after a.
            return (a.CompareDocumentPosition(b) & 4) != 0 ? -1 : 1;
        }
    }
}
