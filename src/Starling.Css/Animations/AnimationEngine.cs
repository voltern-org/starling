using Starling.Css.Properties;
using Starling.Css.Values;
using Starling.Css.WebAnimations;
using Starling.Dom;

namespace Starling.Css.Animations;

/// <summary>
/// CSS Animations runtime — drives `@keyframes`-based property animation
/// (the long-running, declaratively defined kind, as opposed to
/// <c>transition</c>'s implicit-on-change kind handled by
/// <see cref="TransitionEngine"/>).
/// <para>
/// The cascade calls <see cref="OnAnimationsCascaded"/> after computing
/// the element's <c>animation-*</c> properties. The engine diffs the new
/// declaration set against the element's <see cref="CssAnimation"/> objects:
/// new names start, dropped names are canceled, and existing names update
/// their parameters in place (CSS Animations 1 §6 — only the timing
/// properties refresh, not the playback position). Each animation is a
/// Web Animations <see cref="WebAnimation"/> in the document's
/// <see cref="DocumentAnimations"/>, so script controls the same object that
/// the cascade samples. Script animations from <c>element.animate()</c>
/// composite after them.
/// </para>
/// </summary>
public sealed class AnimationEngine
{
    private readonly Dictionary<(Element Element, string? Pseudo), List<Entry>> _active = [];
    private readonly Dictionary<string, KeyframesRule> _keyframes = new(StringComparer.Ordinal);
    private Dictionary<ShadowRoot, Dictionary<string, KeyframesRule>>? _shadowKeyframes;
    // Pending animation DOM-event facts (animationstart / animationiteration /
    // animationend) recorded by Tick. The embedder drains these after the
    // frame's style pass and dispatches real DOM events at a safe point —
    // never synchronously from inside the style/compose path, because
    // listeners mutate the DOM.
    private readonly List<AnimationEventRecord> _pendingEvents = new();
    private readonly Func<AnimationDeclaration, KeyframesRule?> _lookup;

    public AnimationEngine()
        : this(new DocumentAnimations())
    {
    }

    /// <summary>An engine whose animations live in <paramref name="document"/>.</summary>
    public AnimationEngine(DocumentAnimations document)
    {
        ArgumentNullException.ThrowIfNull(document);
        Document = document;
        _lookup = declaration => Lookup(declaration.Name, declaration.NameScope);
    }

    /// <summary>The document animation state that holds every animation this engine samples.</summary>
    public DocumentAnimations Document { get; }

    private sealed class Entry(CssAnimation animation)
    {
        public CssAnimation Animation { get; } = animation;
        public bool StartFired;
        public bool EndFired;
        public double IterationsFired;
        public bool ReportedFinished;
    }

    /// <summary>Current clock — exposed for diagnostics and tests.</summary>
    public double NowMs => Document.Now;

    /// <summary>True when any CSS animation or animation-origin script animation is registered.</summary>
    public bool HasActive => _active.Count > 0 || ActiveElements.Any();

    /// <summary>True when any animation is still advancing — playing or
    /// pending, not finished, paused or idle. The live loop repaints while this
    /// holds and stops (leaving the final frame) once everything settles, so a
    /// finished animation doesn't pin the frame loop on forever.</summary>
    public bool HasInFlight => Document.HasRunningAnimations(static animation =>
        animation is not CssTransition && animation is not CssAnimation { HasKeyframes: false });

    /// <summary>Advances when script adds, removes or controls an animation. A paused, finished or
    /// cancelled script animation changes what paints with no DOM mutation and nothing in flight.</summary>
    public int ScriptChangeVersion => Document.ChangeVersion;

    /// <summary>Inputs to script geometry reads. Seeking or canceling can change
    /// geometry at the same time and without a DOM mutation.</summary>
    public (int Version, double? TimeMs) ScriptLayoutInputs => (Document.ChangeVersion, Document.Targets.Any() ? Document.Now : null);

    /// <summary>Total CSS animation instances across all elements; for tests.</summary>
    public int ActiveCount
    {
        get
        {
            var n = 0;
            foreach (var list in _active.Values)
            {
                n += list.Count;
            }

            return n;
        }
    }

    private readonly List<AnimatedProperty> _layoutScratch = [];

    /// <summary>The elements with at least one CSS or script animation. Incremental
    /// layout marks these dirty every frame: an animation changes their computed
    /// style off the animation clock, with no DOM mutation to record.</summary>
    public IEnumerable<Element> ActiveElements
    {
        get
        {
            foreach (var element in Document.Targets.ToArray())
            {
                foreach (var animation in Document.AnimationsOf(element))
                {
                    if (animation is not CssTransition)
                    {
                        yield return element;
                        break;
                    }
                }
            }
        }
    }

    /// <summary>The elements with at least one CSS animation, however it was cascaded.</summary>
    internal IEnumerable<Element> CssAnimatedElements => _active.Keys.Select(static key => key.Element);

    /// <summary>
    /// Register (or replace) a parsed <c>@keyframes</c> rule by name. The
    /// most recent registration wins per spec — later <c>@keyframes</c> in
    /// the cascade replace earlier ones with the same name.
    /// </summary>
    public void RegisterKeyframes(KeyframesRule rule)
        => _keyframes[rule.Name] = rule;

    internal void RegisterKeyframes(KeyframesRule rule, ShadowRoot? scope)
    {
        if (scope is null)
        {
            RegisterKeyframes(rule);
            return;
        }
        _shadowKeyframes ??= new(ReferenceEqualityComparer.Instance);
        if (!_shadowKeyframes.TryGetValue(scope, out var table))
        {
            _shadowKeyframes.Add(scope, table = new(StringComparer.Ordinal));
        }
        table[rule.Name] = rule with { Scope = scope };
    }

    /// <summary>Clear all registered keyframes (e.g. between stylesheet swaps).</summary>
    public void ClearKeyframes()
    {
        _keyframes.Clear();
        _shadowKeyframes?.Clear();
    }

    /// <summary>True if a <c>@keyframes</c> rule with the given name is
    /// currently registered. Mostly useful for tests + diagnostics.</summary>
    public bool HasKeyframes(string name) => _keyframes.ContainsKey(name);

    private KeyframesRule? Lookup(string name, ShadowRoot? scope)
    {
        if (_shadowKeyframes is { Count: > 0 })
        {
            for (var tree = scope; tree is not null; tree = tree.Host.GetRootNode(default) as ShadowRoot)
            {
                if (_shadowKeyframes.TryGetValue(tree, out var table) && table.TryGetValue(name, out var rule))
                {
                    return rule;
                }
            }
        }

        return GetKeyframes(name);
    }

    internal bool CanPlay(Element element, string? pseudo, string name, ShadowRoot? scope)
    {
        if (Lookup(name, scope) is not null)
        {
            return true;
        }

        // setKeyframes() can leave an existing effect independent of its rule.
        if (_active.TryGetValue((element, pseudo), out var entries))
        {
            foreach (var entry in entries)
            {
                if (entry.Animation.AnimationName == name && entry.Animation.NameScope == scope && entry.Animation.HasKeyframes)
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>Look up a registered <c>@keyframes</c> rule by name; returns
    /// <c>null</c> when no rule by that name exists.</summary>
    public KeyframesRule? GetKeyframes(string name)
        => _keyframes.TryGetValue(name, out var rule) ? rule : null;

    /// <summary>The CSS animations of <paramref name="element"/>, in <c>animation-name</c> order.</summary>
    public IEnumerable<CssAnimation> CssAnimations(Element element)
    {
        if (_active.TryGetValue((element, null), out var list))
        {
            foreach (var entry in list)
            {
                yield return entry.Animation;
            }
        }
    }

    /// <summary>
    /// Diff the element's CSS animations against the newly cascaded
    /// <c>animation-name</c> list and start / update / cancel them
    /// accordingly. Pass <c>null</c> or an empty list to cancel all
    /// animations on the element.
    /// </summary>
    public void OnAnimationsCascaded(
        Element element,
        IReadOnlyList<AnimationDeclaration>? declarations)
        => UpdateDeclarations(element, null, declarations);

    internal void UpdateDeclarations(Element element, string? pseudo, IReadOnlyList<AnimationDeclaration>? declarations)
    {
        var target = (element, pseudo);
        _active.TryGetValue(target, out var list);
        if (list is null && declarations is not { Count: > 0 })
        {
            return;
        }
        var rebuilt = new List<Entry>(declarations?.Count ?? 0);
        const int matched = -2;
        Dictionary<(string Name, ShadowRoot? Scope), int>? last = null;
        int[] previous = [];
        if (list is not null && declarations is { Count: > 0 })
        {
            // CSS Animations 1 §2. Each occurrence owns a separate playback
            // clock. Consume old occurrences of each name from the end.
            last = new(list.Count);
            previous = new int[list.Count];
            for (var i = 0; i < list.Count; i++)
            {
                var animation = list[i].Animation;
                var key = (animation.AnimationName, animation.NameScope);
                previous[i] = last.TryGetValue(key, out var index) ? index : -1;
                last[key] = i;
            }
        }

        if (declarations is not null)
        {
            for (var i = declarations.Count - 1; i >= 0; i--)
            {
                var d = declarations[i];
                if (string.IsNullOrEmpty(d.Name) || !d.QuotedName && d.Name.Equals("none", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var key = (d.Name, d.NameScope);
                if (last is not null && last.TryGetValue(key, out var index) && index >= 0)
                {
                    var existing = list![index];
                    last[key] = previous[index];
                    previous[index] = matched;
                    existing.Animation.NameIndex = i;
                    existing.Animation.UpdateFromStyle(d);
                    rebuilt.Add(existing);
                }
                else
                {
                    var animation = new CssAnimation(Document, element, pseudo, d, i, _lookup);
                    var entry = new Entry(animation);
                    animation.Canceling = _ => QueueCancel(entry);
                    rebuilt.Add(entry);
                }
            }
            rebuilt.Reverse();
        }

        if (list is not null)
        {
            for (var i = 0; i < list.Count; i++)
            {
                if (previous.Length == 0 || previous[i] != matched)
                {
                    list[i].Animation.CancelFromStyle();
                }
            }
        }

        if (rebuilt.Count == 0)
        {
            _active.Remove(target);
        }
        else
        {
            _active[target] = rebuilt;
        }
    }

    /// <summary>Returns the current sampled value for <paramref name="property"/>, or null if no animation affects it.
    /// Keyframe values are used as parsed.</summary>
    // Shipped since v0.1.0 in the Starling.Engine package; kept so compiled hosts still bind.
    [Obsolete("Pass the keyframe resolver explicitly, or null to use keyframe values as parsed.")]
    public CssValue? GetEffective(Element element, PropertyId property) => GetEffective(element, property, resolve: null);

    /// <summary>Returns the current sampled value for <paramref name="property"/>, or null if no animation affects it.
    /// A keyframe missing at offset 0 or 1 takes the nearest keyframe's value.
    /// <paramref name="resolve"/> substitutes references in each keyframe value for
    /// <paramref name="element"/>; when it returns null, the keyframe declaration is
    /// invalid and is skipped.</summary>
    public CssValue? GetEffective(Element element, AnimatedProperty property, Func<CssValue, CssValue?>? resolve)
        => Document.Sample(element, pseudoElement: null, property, underlying: null, resolve);

    /// <summary>Returns the value of <paramref name="property"/> after every
    /// CSS and script animation on <paramref name="element"/> composites over
    /// <paramref name="underlying"/>, or null if no animation affects it. A
    /// keyframe missing at offset 0 or 1 takes the underlying value.</summary>
    public CssValue? GetEffective(Element element, AnimatedProperty property, CssValue underlying, Func<CssValue, CssValue?>? resolve)
        => Document.Sample(element, pseudoElement: null, property, underlying, resolve);

    /// <summary>
    /// Enumerate the distinct properties currently targeted by
    /// any animation on <paramref name="element"/>. Returns an empty
    /// sequence if the element has no animations or none of their
    /// keyframes touch a recognised property.
    /// </summary>
    public IEnumerable<AnimatedProperty> ActiveProperties(Element element) => Document.AnimatedProperties(element, pseudoElement: null);

    /// <summary>
    /// True when at least one animation on <paramref name="element"/>
    /// targets a layout-affecting property (width, margin, font-size, …), so
    /// incremental layout must recompute the element's box. False when every
    /// animated property is paint- or composite-only (transform, opacity, color,
    /// …) — those need only a repaint, not a relayout. Conservatively returns
    /// true when no recognised animated property is found, so an unknown
    /// animation still gets a (correct) relayout.
    /// </summary>
    public bool HasLayoutAffectingProperty(Element element)
    {
        var properties = _layoutScratch;
        properties.Clear();
        Document.CollectAnimatedProperties(element, pseudoElement: null, properties);
        if (properties.Count == 0)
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

    /// <summary>Advance the document clock to <paramref name="nowMs"/> on the
    /// host's scale and update every animation. Returns the number of CSS
    /// animations that finished during this tick.</summary>
    public int Tick(double nowMs)
    {
        Document.AdvanceClock(FrameClockSource.Host, nowMs);
        return Update();
    }

    /// <summary>Updates every animation at the document's current time and
    /// queues CSS animation event facts. Returns the number of CSS animations
    /// that finished.</summary>
    internal int Update()
    {
        Document.UpdateAnimations();
        var completed = 0;
        foreach (var list in _active.Values)
        {
            foreach (var entry in list)
            {
                var finished = entry.Animation.PlayState == WebAnimations.AnimationPlayState.Finished;
                if (finished && !entry.ReportedFinished)
                {
                    completed++;
                }

                entry.ReportedFinished = finished;

                // Lifecycle DOM events fire only for animations that actually
                // run — an animation-name without a registered @keyframes rule
                // creates no animation (CSS Animations 1 §3).
                if (entry.Animation.HasKeyframes)
                {
                    CollectLifecycleEvents(entry, _pendingEvents);
                }
            }
        }

        return completed;
    }

    /// <summary>True when Tick queued animation DOM-event facts not yet drained.</summary>
    public bool HasPendingEvents => _pendingEvents.Count > 0;

    /// <summary>Move all pending animation DOM-event facts into
    /// <paramref name="into"/> (appended in fire order) and clear the queue.
    /// The embedder calls this after the frame's style pass and dispatches the
    /// corresponding DOM events through the bindings layer.</summary>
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

    /// <summary>Cancel the CSS animations of <paramref name="element"/> (detached element cleanup).</summary>
    public void Forget(Element element)
    {
        UpdateDeclarations(element, null, null);
        UpdateDeclarations(element, "::marker", null);
        UpdateDeclarations(element, "::before", null);
        UpdateDeclarations(element, "::after", null);
    }

    /// <summary>Cancel every CSS animation and forget the keyframes — for tests.</summary>
    public void Reset()
    {
        foreach (var (element, pseudo) in _active.Keys.ToArray())
        {
            UpdateDeclarations(element, pseudo, null);
        }

        ClearKeyframes();
        _pendingEvents.Clear();
    }

    // [Spec] CSS Animations 2 §4.2: going idle from the before or active phase fires
    // animationcancel, with the active time it reached, at the time it is canceled. A later
    // play() starts it over, so its start, iterations and end fire again.
    private void QueueCancel(Entry entry)
    {
        var animation = entry.Animation;
        if (!entry.EndFired && animation.HasKeyframes && animation.Effect is { } effect && animation.CurrentTime is { } local
            && effect.Timing.Iterations > 0)
        {
            var timing = effect.Timing;
            var activeMs = double.IsInfinity(timing.Iterations) ? double.PositiveInfinity : timing.IterationDurationMs * timing.Iterations;
            var elapsed = Math.Clamp(local - timing.Delay, 0, activeMs);
            _pendingEvents.Add(new AnimationEventRecord(animation.OwningElement!, AnimationEventKind.AnimationCancel,
                animation.AnimationName, elapsed / 1000.0) { Animation = animation, PseudoElement = animation.OwningPseudoElement });
        }

        entry.StartFired = false;
        entry.EndFired = false;
        entry.IterationsFired = 0;
    }

    // ---- CSS animation DOM events (CSS Animations 1 §5) --------------------
    // Follows the events-on-sample model from CSS Animations 2: each tick
    // compares the playback head against the boundaries not yet reported and
    // queues at most one animationstart / animationiteration / animationend
    // fact each. elapsedTime values are seconds, excluding the delay phase.
    private static void CollectLifecycleEvents(Entry entry, List<AnimationEventRecord> sink)
    {
        var animation = entry.Animation;
        if (animation.PlayState is WebAnimations.AnimationPlayState.Idle or WebAnimations.AnimationPlayState.Paused
            || animation.Effect is not { } effect || animation.CurrentTime is not { } local)
        {
            return;
        }

        var timing = effect.Timing;
        // An iteration count of 0 never reaches the active phase; stay silent.
        if (timing.Iterations <= 0)
        {
            return;
        }

        var element = animation.OwningElement!;
        var elapsed = local - timing.Delay;
        if (elapsed < 0)
        {
            return; // still inside the delay phase — nothing fires
        }

        var duration = timing.IterationDurationMs;
        var iterations = timing.Iterations;
        var activeMs = double.IsInfinity(iterations) ? double.PositiveInfinity : duration * iterations;

        if (!entry.StartFired)
        {
            entry.StartFired = true;
            // §5: elapsedTime = min(max(-delay, 0), active duration) — zero
            // unless the delay is negative (the head starts mid-animation).
            var startElapsed = Math.Min(Math.Max(-timing.Delay, 0), activeMs);
            sink.Add(new AnimationEventRecord(element, AnimationEventKind.AnimationStart, animation.AnimationName, startElapsed / 1000.0)
                { Animation = animation, PseudoElement = animation.OwningPseudoElement });
        }

        // A tick at/past the end of the active interval reports animationend
        // only: animationiteration never fires when an animationend fires at
        // the same sample (CSS Animations 2).
        var ended = !double.IsInfinity(iterations) && elapsed >= activeMs;

        if (duration > 0 && !ended)
        {
            // At most one event per tick — when a slow frame skips several
            // boundaries, report only the latest (CSS Animations 2 sampling).
            var boundaries = Math.Floor(elapsed / duration);
            if (!double.IsInfinity(iterations))
            {
                boundaries = Math.Min(boundaries, Math.Ceiling(iterations) - 1);
            }

            if (entry.IterationsFired < boundaries)
            {
                entry.IterationsFired = boundaries;
                sink.Add(new AnimationEventRecord(element, AnimationEventKind.AnimationIteration, animation.AnimationName, boundaries * duration / 1000.0)
                    { Animation = animation, PseudoElement = animation.OwningPseudoElement });
            }
        }

        if (!entry.EndFired && ended)
        {
            entry.EndFired = true;
            sink.Add(new AnimationEventRecord(element, AnimationEventKind.AnimationEnd, animation.AnimationName, activeMs / 1000.0)
                { Animation = animation, PseudoElement = animation.OwningPseudoElement });
        }
    }
}

/// <summary>
/// Snapshot of the <c>animation-*</c> cascade for a single layer
/// (one entry in a comma-separated animation shorthand). The engine binds
/// one of these to a matching <see cref="KeyframesRule"/>.
/// </summary>
public sealed record AnimationDeclaration(
    string Name,
    double DurationMs,
    double DelayMs,
    TimingFunction TimingFunction,
    double IterationCount,
    AnimationDirection Direction,
    AnimationFillMode FillMode,
    AnimationPlayState PlayState)
{
    // The string "none" names a keyframes rule. The keyword disables it.
    internal bool QuotedName { get; init; }
    internal ShadowRoot? NameScope { get; init; }
    internal CompositeOperation Composition { get; init; }
}

public enum AnimationDirection { Normal, Reverse, Alternate, AlternateReverse }
public enum AnimationFillMode { None, Forwards, Backwards, Both }
public enum AnimationPlayState { Running, Paused }
