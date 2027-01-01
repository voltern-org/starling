using System.Runtime.CompilerServices;
using Starling.Css.Cascade;
using Starling.Css.CounterStyle;
using Starling.Css.Parser;
using Starling.Css.Properties;
using Starling.Css.Selectors;
using Starling.Css.Values;
using Starling.Dom;

namespace Starling.Css.Animations;

/// <summary>
/// Stitches <see cref="AnimationEngine"/> + <see cref="TransitionEngine"/>
/// into the cascade. Given a statically-cascaded <see cref="ComputedStyle"/>
/// and the current monotonic clock, <see cref="Compose"/> feeds new
/// cascaded values to the underlying engines (driving animation start/stop
/// and transition triggering) and returns a <see cref="ComputedStyle"/> with
/// the engines' current samples overlaid on top.
/// <para>
/// Effective-value priority (CSS Animations 1 §3.2):
/// <c>transition &gt; animation &gt; static cascade</c>.
/// </para>
/// </summary>
public sealed class AnimationCompositor
{
    private readonly AnimationEngine _animations;
    private readonly TransitionEngine _transitions;
    private readonly SvgPathAnimations _paths = new();

    // Per-element cache so re-cascades that produce the same animation list
    // don't restart playback.
    private readonly Dictionary<(Element Element, string? Pseudo), IReadOnlyList<AnimationDeclaration>> _lastDecls = [];
    // Before-change style per element (CSS Transitions 1 §3): the static
    // cascade last observed, which the next style change transitions from.
    // Weak keys, so a removed element takes its entry with it.
    private readonly ConditionalWeakTable<Element, ComputedStyle> _beforeChange = new();
    private readonly CustomPropertyFrames _customFrames;

    // The style each style Compose returned overlaid.
    private readonly ConditionalWeakTable<ComputedStyle, ComputedStyle> _composedFrom = new();

    // Sample's results for the clock and animations they were sampled at.
    private readonly Dictionary<Element, (ComputedStyle Base, ComputedStyle? Parent, ComputedStyle Frame)> _samples = new(ReferenceEqualityComparer.Instance);
    private (double Now, int Version) _samplesAt = (double.NaN, -1);

    public AnimationCompositor(AnimationEngine animations, TransitionEngine transitions)
    {
        ArgumentNullException.ThrowIfNull(animations);
        ArgumentNullException.ThrowIfNull(transitions);
        _animations = animations;
        _transitions = transitions;
        _customFrames = new CustomPropertyFrames(animations, transitions, StaticStyle, FrameFont);
    }

    // A timeline can span several layouts. Revert uses the engine that
    // registered the current keyframes and its user and user-agent sheets.
    internal StyleEngine? Cascade
    {
        get => _customFrames.Cascade;
        set => _customFrames.Cascade = value;
    }

    private ComputedStyle? StaticStyle(Element element) => _beforeChange.TryGetValue(element, out var style) ? style : null;

    /// <summary>
    /// The elements whose computed geometry the animated custom properties
    /// change this frame, through the declarations that read them.
    /// </summary>
    public IEnumerable<Element> CustomPropertyLayoutTargets() => _customFrames.LayoutTargets();

    /// <summary>The value <c>commitStyles()</c> writes for the custom
    /// property <paramref name="key"/>: the effects through
    /// <paramref name="last"/> over the element's own value, typed by its
    /// registration. Null when no effect sets it.</summary>
    public IReadOnlyList<CssComponentValue>? CommitValue(WebAnimations.WebAnimation last, Element element, AnimatedProperty.Custom key)
    {
        ArgumentNullException.ThrowIfNull(last);
        ArgumentNullException.ThrowIfNull(element);
        ArgumentNullException.ThrowIfNull(key);
        return _customFrames.SampleThrough(last, element, key);
    }

    /// <summary>
    /// The elements whose styles the animations and transitions can change at
    /// any time, when every change is to a property <paramref name="changes"/>
    /// accepts and stays on its element. Null when one reaches another
    /// property, a pseudo-element or a descendant. The set is reused by the
    /// next call.
    /// </summary>
    public IReadOnlySet<Element>? ElementsChangingOnly(Func<PropertyId, bool> changes)
    {
        ArgumentNullException.ThrowIfNull(changes);
        var elements = _changing;
        elements.Clear();
        var document = _animations.Document;
        foreach (var element in document.Targets)
        {
            var animations = document.AnimationsOf(element);
            for (var a = 0; a < animations.Count; a++)
            {
                switch (animations[a])
                {
                    case WebAnimations.CssTransition transition:
                        if (transition.Property is AnimatedProperty.Standard { Id: var id } && !changes(id))
                        {
                            return null;
                        }

                        break;
                    case { Effect: WebAnimations.KeyframeEffect effect }:
                        if (effect.PseudoElement is not null)
                        {
                            return null;
                        }

                        var properties = effect.TargetProperties();
                        for (var p = 0; p < properties.Count; p++)
                        {
                            if (properties[p] is AnimatedProperty.Standard { Id: var standard } && !changes(standard))
                            {
                                return null;
                            }
                        }

                        break;
                }
            }

            elements.Add(element);
        }

        foreach (var element in _transitions.ActiveElements)
        {
            var properties = _transitions.ActiveProperties(element);
            for (var p = 0; p < properties.Count; p++)
            {
                if (properties[p] is AnimatedProperty.Standard { Id: var id } && !changes(id))
                {
                    return null;
                }
            }

            elements.Add(element);
        }

        // An animated custom property changes the declarations that read it.
        foreach (var (element, frame) in _customFrames.Frames())
        {
            if (frame.Propagates)
            {
                return null;
            }

            foreach (var property in frame.Values.Keys)
            {
                if (!changes(property))
                {
                    return null;
                }
            }

            elements.Add(element);
        }

        return elements;
    }

    private readonly HashSet<Element> _changing = new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// Adds to <paramref name="into"/> each element whose own style an
    /// animation or transition changes in a property <paramref name="touches"/>
    /// accepts. Effects on pseudo-elements are left out.
    /// </summary>
    public void AddElementsAnimating(Func<PropertyId, bool> touches, ISet<Element> into)
    {
        ArgumentNullException.ThrowIfNull(touches);
        ArgumentNullException.ThrowIfNull(into);
        var document = _animations.Document;
        foreach (var element in document.Targets)
        {
            var animations = document.AnimationsOf(element);
            for (var a = 0; a < animations.Count && !into.Contains(element); a++)
            {
                switch (animations[a])
                {
                    case WebAnimations.CssTransition { Property: AnimatedProperty.Standard { Id: var id } } when touches(id):
                        into.Add(element);
                        break;
                    case { Effect: WebAnimations.KeyframeEffect { PseudoElement: null } effect }:
                        var properties = effect.TargetProperties();
                        for (var p = 0; p < properties.Count; p++)
                        {
                            if (properties[p] is AnimatedProperty.Standard { Id: var standard } && touches(standard))
                            {
                                into.Add(element);
                                break;
                            }
                        }

                        break;
                }
            }
        }

        foreach (var element in _transitions.ActiveElements)
        {
            var properties = _transitions.ActiveProperties(element);
            for (var p = 0; p < properties.Count; p++)
            {
                if (properties[p] is AnimatedProperty.Standard { Id: var id } && touches(id))
                {
                    into.Add(element);
                    break;
                }
            }
        }

        foreach (var (element, frame) in _customFrames.Frames())
        {
            foreach (var property in frame.Values.Keys)
            {
                if (touches(property))
                {
                    into.Add(element);
                    break;
                }
            }
        }
    }

    /// <summary>Updates CSS animations and transitions from the static cascade
    /// before a frame or a computed-style read samples the element.</summary>
    /// <returns>The current static inheritance parent, when cached.</returns>
    public ComputedStyle? ObserveStyle(Element element, ComputedStyle staticStyle, CascadeCache cache)
    {
        ArgumentNullException.ThrowIfNull(element);
        ArgumentNullException.ThrowIfNull(staticStyle);
        ArgumentNullException.ThrowIfNull(cache);

        // A cascade-only style query can reach the child before layout sees
        // its parent. Apply changed ancestors from the root down, as in layout.
        ComputedStyle? inherited = null;
        List<(Element Element, ComputedStyle Style)>? changed = null;
        var current = element;
        while (FlatTree.InheritanceParent(current) is { } parent && cache.TryGet(parent, out var style))
        {
            inherited ??= style;
            if (ReferenceEquals(StaticStyle(parent), style))
            {
                break;
            }
            (changed ??= []).Add((parent, style));
            current = parent;
        }
        if (changed is not null)
        {
            for (var i = changed.Count - 1; i >= 0; i--)
            {
                ObserveStyle(changed[i].Element, changed[i].Style);
            }
        }

        ObserveStyle(element, staticStyle);
        return inherited;
    }

    /// <summary>Updates CSS animations and transitions from the static cascade
    /// before a frame or a computed-style read samples the element.</summary>
    public void ObserveStyle(Element element, ComputedStyle staticStyle)
    {
        ArgumentNullException.ThrowIfNull(element);
        ArgumentNullException.ThrowIfNull(staticStyle);
        if (element is Dom.Svg.SvgPathElement path)
        {
            _paths.Observe(path, _animations.Document);
        }

        _beforeChange.TryGetValue(element, out var before);
        var hides = IsUndisplayed(staticStyle);
        if (hides && before is not null && !IsUndisplayed(before) && DeclaresTimedTransition(staticStyle))
        {
            // A discrete exit can keep the element rendered and allow its
            // other properties to transition until display reaches none.
            _transitions.OnValueChanged(element, PropertyId.Display,
                before.Get(PropertyId.Display), staticStyle.Get(PropertyId.Display), staticStyle.Get);
        }
        var hidden = hides && _transitions.GetTransition(element, PropertyId.Display) is null;

        // Compare the static values before and after this style change.
        if (hidden)
        {
            // CSS Transitions 2 §3. An undisplayed element cannot start
            // transitions and loses the ones that are still in flight.
            _transitions.Forget(element);
            _beforeChange.AddOrUpdate(element, staticStyle);
            if (before is not null && !IsUndisplayed(before))
            {
                ForgetUndisplayedDescendants(element);
            }
        }
        else if (before is null)
        {
            _beforeChange.Add(element, staticStyle);
        }
        else if (!ReferenceEquals(before, staticStyle))
        {
            // An unrendered element has no before-change style for a new
            // transition. Existing exit transitions can still reverse.
            if ((!IsUndisplayed(before) && DeclaresTimedTransition(staticStyle)) || _transitions.HasActiveTransition(element))
            {
                var transitionProperty = PhysicalTransitionProperty(staticStyle, staticStyle.Get(PropertyId.TransitionProperty));
                _transitions.CancelUnmatched(element, transitionProperty);
                Func<PropertyId, CssValue?> read = p => p == PropertyId.TransitionProperty ? transitionProperty
                    : staticStyle.TryGet(p, out var v) ? v : null;
                var candidates = TransitionEngine.Candidates(before.Get(PropertyId.TransitionBehavior), staticStyle.Get(PropertyId.TransitionBehavior));
                KeyframeValueResolver? colors = null;
                KeyframeValueResolver? previous = null;
                KeyframeValueResolver? current = null;
                foreach (var prop in candidates)
                {
                    if (hides && prop == PropertyId.Display)
                    {
                        continue;
                    }
                    if (before.TryGet(prop, out var oldVal) && staticStyle.TryGet(prop, out var newVal)
                        && (!ReferenceEquals(oldVal, newVal)
                            || !ReferenceEquals(before.NameScopes?.For(prop), staticStyle.NameScopes?.For(prop))))
                    {
                        if (FollowsAncestorTransition(element, before, staticStyle, prop))
                        {
                            continue;
                        }

                        // CSS Transitions §3 samples prior effects at the
                        // same time over both styles. A full replacement
                        // masks a change, but an implicit endpoint or an
                        // additive effect can still depend on that change.
                        if (_animations.Document.AnimatesProperty(element, prop))
                        {
                            var parent = InheritanceSource(element, null);
                            previous ??= new KeyframeValueResolver();
                            previous.Reset(Cascade, element, before, before.CustomProperties, parent);
                            previous.Property = prop;
                            current ??= new KeyframeValueResolver();
                            current.Reset(Cascade, element, staticStyle, staticStyle.CustomProperties, parent);
                            current.Property = prop;
                            oldVal = _animations.GetEffective(element, prop, previous.Endpoint(oldVal), previous.Resolve) ?? oldVal;
                            newVal = _animations.GetEffective(element, prop, current.Endpoint(newVal), current.Resolve) ?? newVal;
                        }

                        if (AllowsKeywords(staticStyle, prop))
                        {
                            oldVal = Interpolator.SizeEndpoint(oldVal);
                            newVal = Interpolator.SizeEndpoint(newVal);
                        }
                        else if (UsesCurrentColor(prop))
                        {
                            if (CssValueEquality.DeepEquals(oldVal, newVal))
                            {
                                continue;
                            }
                            if (colors is null)
                            {
                                colors = new KeyframeValueResolver();
                                colors.Reset(Cascade, element, staticStyle, staticStyle.CustomProperties, InheritanceSource(element, null));
                            }
                            colors.Property = prop;
                            // Keep currentColor in the effect. Its value can change on
                            // every frame as the color property itself transitions.
                            _transitions.ApplyChange(element, prop, oldVal, newVal, read, colors.ResolveEndpoint);
                            continue;
                        }

                        if (prop is PropertyId.ListStyleType or PropertyId.Content)
                        {
                            var from = CounterValues.HasScopedStyle(prop, oldVal) ? before.NameScopes?.For(prop) : null;
                            var to = CounterValues.HasScopedStyle(prop, newVal) ? staticStyle.NameScopes?.For(prop) : null;
                            _transitions.ApplyChange(element, prop, oldVal, newVal, read, null, from, to);
                        }
                        else
                        {
                            _transitions.OnValueChanged(element, prop, oldVal, newVal, read);
                        }
                    }
                }

                OnCustomPropertiesChanged(element, before, staticStyle, read);
            }

            _beforeChange.AddOrUpdate(element, staticStyle);
        }

        // Newly declared or canceled CSS animations enter the effect
        // stack only after comparing the styles for transitions.
        ObserveAnimations(element, null, hidden ? null : staticStyle);
        if (_lastDecls.Count > 0)
        {
            if (hidden || !CssDisplay.IsListItem(staticStyle.Get(PropertyId.Display)))
            {
                ObserveAnimations(element, "::marker", null);
            }
            if (hidden)
            {
                ObserveAnimations(element, "::before", null);
                ObserveAnimations(element, "::after", null);
            }
        }
    }

    private void ObserveAnimations(Element element, string? pseudo, ComputedStyle? style)
    {
        var target = (element, pseudo);
        if (style is null || style.Get(PropertyId.AnimationName) is CssKeyword { Name: "none" })
        {
            if (_lastDecls.Remove(target))
            {
                _animations.UpdateDeclarations(element, pseudo, null);
            }
            return;
        }

        var decls = BuildDeclarations(style, _animations, element, pseudo);
        if (_lastDecls.TryGetValue(target, out var prior) ? !DeclsEqual(prior, decls) : decls.Count > 0)
        {
            _animations.UpdateDeclarations(element, pseudo, decls);
            if (decls.Count == 0)
            {
                _lastDecls.Remove(target);
            }
            else
            {
                _lastDecls[target] = decls;
            }
        }
    }

    // CSS Transitions §3. A value that follows an ancestor's running
    // transition already changes with each frame. A changed declaration
    // still gets its own transition toward the parent's after-change value.
    private bool FollowsAncestorTransition(Element element, ComputedStyle before, ComputedStyle after, PropertyId property)
    {
        if (_transitions.ActiveCount == 0 || _transitions.GetTransition(element, property) is not null)
        {
            return false;
        }

        if (before.Inherited?.Contains(property) != true || after.Inherited?.Contains(property) != true)
        {
            if (before.FontDependents is not { FontSize: { } oldSize } oldFont
                || after.FontDependents is not { FontSize: { } newSize } newFont
                || !CssValueEquality.DeepEquals(oldSize, newSize)
                || Specified(newFont, property) is not { } value
                || !CssValueEquality.DeepEquals(value, Specified(oldFont, property)))
            {
                return false;
            }

            property = PropertyId.FontSize;
        }

        while (FlatTree.InheritanceParent(element) is { } parent)
        {
            if (_transitions.GetTransition(parent, property) is not null)
            {
                return true;
            }

            if (StaticStyle(parent)?.Inherited?.Contains(property) != true)
            {
                break;
            }
            element = parent;
        }
        return false;

        static CssValue? Specified(FontDependents font, PropertyId id)
        {
            if (id == PropertyId.FontSize)
            {
                return font.FontSize;
            }
            if (id == PropertyId.LineHeight)
            {
                return font.LineHeight;
            }
            for (var i = 0; i < font.Lengths.Count; i++)
            {
                if (font.Lengths[i].Key == id)
                {
                    return font.Lengths[i].Value;
                }
            }
            return null;
        }
    }

    /// <summary>
    /// Sample the engines at <paramref name="nowMs"/> and return a
    /// <see cref="ComputedStyle"/> where any animation- or transition-driven
    /// property values overlay the static cascade. Returns
    /// <paramref name="staticStyle"/> unchanged when no animation /
    /// transition is in flight for <paramref name="element"/>.
    /// <paramref name="parentFrame"/>, when given, is the parent's style for
    /// this frame, whose animated font the element's font-relative values
    /// follow, and <paramref name="rootFrame"/> the root's font for this
    /// frame, which its rem and rlh values follow.
    /// </summary>
    public ComputedStyle Compose(Element element, ComputedStyle staticStyle, double nowMs, ComputedStyle? parentFrame = null, RootFontFrame? rootFrame = null)
    {
        ObserveStyle(element, staticStyle);

        // Overlay the animation and transition samples. A transition
        // applies at the transition origin and wins (§3.2).
        var followed = FontFrame.FollowParent(element, staticStyle, parentFrame, rootFrame);
        var composed = Overlay(element, followed, parentFrame, rootFrame);
        if (!ReferenceEquals(composed, followed))
        {
            _composedFrom.AddOrUpdate(composed, followed);
        }

        return composed;
    }


    /// <summary>
    /// Sampling-only compose: overlays the current animation + transition
    /// samples onto <paramref name="baseStyle"/> WITHOUT the declaration
    /// diffing and transition-trigger detection of
    /// <see cref="Compose"/>. For pure animation ticks — frames where no
    /// static style changed (any style-affecting mutation forces a relayout,
    /// and the relayout's box-tree build runs the full <see cref="Compose"/>
    /// with a fresh static cascade) — those steps are no-ops by definition,
    /// and skipping them lets the caller pass the box's last-relayout style
    /// as the base instead of re-running the whole ancestor cascade per
    /// element per frame. Feeding a BAKED (already-composed) style through
    /// the full <see cref="Compose"/> would poison the transition snapshots
    /// with mid-tween values; this entry point has no such hazard.
    /// </summary>
    public ComputedStyle Sample(Element element, ComputedStyle baseStyle)
        => SampleWithParent(element, baseStyle, inheritanceSource: null);

    /// <summary>Samples with the current inheritance parent for a cascade-only style query.</summary>
    public ComputedStyle SampleWithParent(Element element, ComputedStyle baseStyle, ComputedStyle? inheritanceSource)
    {
        ArgumentNullException.ThrowIfNull(element);
        ArgumentNullException.ThrowIfNull(baseStyle);

        // Paint and hit testing ask for one box's style many times a frame.
        var document = _animations.Document;
        var at = (document.Now, document.ChangeVersion);
        if (at != _samplesAt)
        {
            _samples.Clear();
            _parentFrames.Clear();
            _passesOn.Clear();
            AddElementsAnimating(static _ => true, _passesOn);
            _samplesAt = at;
        }
        else if (_samples.TryGetValue(element, out var sample) && ReferenceEquals(sample.Base, baseStyle)
            && ReferenceEquals(sample.Parent, inheritanceSource))
        {
            return sample.Frame;
        }

        // A style Compose returned holds the samples of its frame, and an
        // effect whose keyframes leave an offset out reads the underlying
        // value, so the frame overlays the style Compose started from.
        var underlying = _composedFrom.TryGetValue(baseStyle, out var from) ? from : baseStyle;
        var parentFrame = ParentFrame(element);
        var followed = parentFrame is null ? underlying : FontFrame.FollowParent(element, underlying, parentFrame, root: null);
        var frame = Overlay(element, followed, parentFrame ?? inheritanceSource, rootFrame: null);
        _samples[element] = (baseStyle, inheritanceSource, frame);
        return frame;
    }

    /// <summary>
    /// The length context <paramref name="element"/>'s font gives it in this
    /// frame: the font it inherits from an animated ancestor, under its own
    /// animated font size and line height. Null when it is the cascade's.
    /// A font keyframe that reads a custom property reads its static value,
    /// since the custom properties' frame reads this font.
    /// </summary>
    private CssResolutionContext? FrameFont(Element element, ComputedStyle staticStyle)
    {
        var parentFrame = ParentFrame(element);
        var transitioned = _transitions.ActiveProperties(element);
        var animated = new List<AnimatedProperty>();
        _animations.Document.CollectAnimatedProperties(element, pseudoElement: null, animated);
        var font = AnimatedProperty.For(PropertyId.FontSize);
        var ratio = AnimatedProperty.For(PropertyId.FontSizeAdjust);
        var lineHeight = AnimatedProperty.For(PropertyId.LineHeight);
        if (parentFrame is null && !animated.Contains(font) && !animated.Contains(ratio) && !animated.Contains(lineHeight)
            && !transitioned.Contains(font) && !transitioned.Contains(ratio) && !transitioned.Contains(lineHeight))
        {
            return null;
        }

        var style = parentFrame is null ? staticStyle : FontFrame.FollowParent(element, staticStyle, parentFrame, root: null);
        var resolver = new KeyframeValueResolver();
        resolver.Reset(Cascade, element, style, staticStyle.CustomProperties, InheritanceSource(element, parentFrame));
        var isRoot = FlatTree.InheritanceParent(element) is null;
        var customProperties = staticStyle.CustomProperties;
        var overrides = new Dictionary<PropertyId, CssValue>();
        var context = style.LengthContext;
        var fontSize = SampleFirst(element, PropertyId.FontSize, style, resolver, animated, transitioned);
        var fontPx = fontSize is CssLength { Unit: CssLengthUnit.Px } px ? px.Value : style.LengthContext.FontSizePx;
        var adjustment = SampleFirst(element, PropertyId.FontSizeAdjust, style, resolver, animated, transitioned);
        if (adjustment is not null)
        {
            overrides[PropertyId.FontSizeAdjust] = adjustment;
        }
        if (fontSize is not null || adjustment is not null)
        {
            context = FontFrame.Resolve(element, style, fontPx, style.FontSizeContext, parentFrame: null, animatedLineHeight: null, overrides, root: null, isRoot, ref customProperties);
            resolver.LengthContext = context;
        }
        var animatedLineHeight = SampleFirst(element, PropertyId.LineHeight, style, resolver, animated, transitioned);
        if (animatedLineHeight is not null)
        {
            context = FontFrame.Resolve(element, style, fontPx, style.FontSizeContext, parentFrame: null, animatedLineHeight, overrides, root: null, isRoot, ref customProperties);
        }

        return context.Equals(staticStyle.LengthContext) ? null : context;
    }

    // The animated elements, whose frames may give their children other values.
    private readonly HashSet<Element> _passesOn = new(ReferenceEqualityComparer.Instance);

    // Each parent's frame as its children inherit it, or null when it is the cascade's.
    private readonly Dictionary<Element, ComputedStyle?> _parentFrames = new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// The style <paramref name="element"/> inherits from in this frame: its
    /// parent's computed style with the parent's own animations and what the
    /// parent inherits from an animated ancestor (CSS Cascade 5 §7.2). Null
    /// when no ancestor animates, so the cascade's parent stands.
    /// </summary>
    private ComputedStyle? ParentFrame(Element element)
    {
        if (_passesOn.Count == 0 || FlatTree.InheritanceParent(element) is not { } parent)
        {
            return null;
        }

        if (_parentFrames.TryGetValue(parent, out var known))
        {
            return known;
        }

        ComputedStyle? frame = null;
        var grandFrame = ParentFrame(parent);
        if ((grandFrame is not null || _passesOn.Contains(parent)) && StaticStyle(parent) is { } parentStatic)
        {
            var followed = grandFrame is null ? parentStatic : FontFrame.FollowParent(parent, parentStatic, grandFrame, root: null);
            var composed = Overlay(parent, followed, grandFrame, rootFrame: null);
            frame = ReferenceEquals(composed, parentStatic) ? null : composed;
        }

        _parentFrames[parent] = frame;
        return frame;
    }

    // CSS Properties and Values API 1 §2.6: a registered custom property
    // transitions by its syntax. An unregistered one only animates discretely,
    // so it never starts a transition.
    private void OnCustomPropertiesChanged(Element element, ComputedStyle before, ComputedStyle after, Func<PropertyId, CssValue?> read)
    {
        foreach (var (name, registration) in after.Registrations)
        {
            if (registration.Syntax.IsUniversal
                || !before.CustomProperties.TryGetValue(name, out var oldTokens)
                || !after.CustomProperties.TryGetValue(name, out var newTokens)
                || ReferenceEquals(oldTokens, newTokens))
            {
                continue;
            }

            _transitions.OnValueChanged(
                element,
                AnimatedProperty.For(name),
                new PropertiesValues.RegisteredPropertyValue(oldTokens, registration.Syntax),
                new PropertiesValues.RegisteredPropertyValue(newTokens, registration.Syntax),
                read);
        }
    }

    private ComputedStyle? InheritanceSource(Element element, ComputedStyle? parentFrame)
        => parentFrame ?? (FlatTree.InheritanceParent(element) is { } parent ? StaticStyle(parent) : null);

    private ComputedStyle Overlay(Element element, ComputedStyle baseStyle, ComputedStyle? parentFrame, RootFontFrame? rootFrame)
    {
        var customFrame = _customFrames.For(element);
        if (customFrame is null && !_animations.Document.HasAnimations(element) && !_transitions.HasActiveTransition(element))
        {
            // A style composed while an animation ran no longer acts as if will-change named its properties.
            var staticFrame = baseStyle.WithAnimatedWillChange(null, baseStyle.NameScopes);
            ObserveOverlay(element, staticFrame);
            return staticFrame;
        }

        // A frame samples every animated element, so the working state is
        // reused. A reentrant call takes its own.
        var scratch = _scratch ?? new OverlayScratch();
        _scratch = null;
        try
        {
            var frame = Overlay(element, baseStyle, parentFrame, rootFrame, customFrame, scratch);
            ObserveOverlay(element, frame);
            return frame;
        }
        finally
        {
            scratch.Animated.Clear();
            scratch.Overrides.Clear();
            _scratch = scratch;
        }
    }

    // CSS Position 4 §3.3: an element in the top layer renders there only while
    // its computed overlay is auto.
    private static void ObserveOverlay(Element element, ComputedStyle style)
        => element.SetRenderedInTopLayer(style.Get(PropertyId.Overlay) is CssKeyword { Name: "auto" });

    private OverlayScratch? _scratch = new();

    private sealed class OverlayScratch
    {
        public List<AnimatedProperty> Animated { get; } = [];

        public Dictionary<PropertyId, CssValue> Overrides { get; } = [];

        public KeyframeValueResolver Resolver { get; } = new();
    }

    private ComputedStyle Overlay(Element element, ComputedStyle baseStyle, ComputedStyle? parentFrame, RootFontFrame? rootFrame,
        CustomPropertyFrame? customFrame, OverlayScratch scratch)
    {
        Dictionary<PropertyId, CssValue>? overrides = null;
        var customProperties = customFrame?.CustomProperties ?? baseStyle.CustomProperties;
        var resolver = scratch.Resolver;
        resolver.Reset(Cascade, element, baseStyle, customProperties, InheritanceSource(element, parentFrame));
        var animated = scratch.Animated;
        _animations.Document.CollectAnimatedProperties(element, pseudoElement: null, animated);
        var transitioned = _transitions.ActiveProperties(element);
        var isRoot = FlatTree.InheritanceParent(element) is null;
        if (rootFrame is { } root && !isRoot)
        {
            resolver.LengthContext = baseStyle.LengthContext with
            {
                RootFontSizePx = root.FontSizePx,
                RootLineHeightPx = root.LineHeightPx,
                RootMetrics = root.Metrics,
            };
        }

        // The font samples first, so the element's font-relative lengths,
        // static or in keyframes, resolve against the font this frame paints with.
        var fontSize = SampleFirst(element, PropertyId.FontSize, baseStyle, resolver, animated, transitioned) ?? FrameValue(customFrame, PropertyId.FontSize);
        var adjustment = SampleFirst(element, PropertyId.FontSizeAdjust, baseStyle, resolver, animated, transitioned) ?? FrameValue(customFrame, PropertyId.FontSizeAdjust);
        var fontPx = fontSize is CssLength { Unit: CssLengthUnit.Px } size ? size.Value : baseStyle.LengthContext.FontSizePx;
        CssResolutionContext? lengthContext = null;
        if (fontSize is CssLength { Unit: CssLengthUnit.Px } || adjustment is not null)
        {
            overrides = scratch.Overrides;
            if (adjustment is not null)
            {
                overrides[PropertyId.FontSizeAdjust] = adjustment;
            }
            lengthContext = FontFrame.Resolve(element, baseStyle, fontPx, baseStyle.FontSizeContext, parentFrame: null, animatedLineHeight: null, overrides, rootFrame, isRoot, ref customProperties);
            resolver.LengthContext = lengthContext;
        }

        var lineHeight = SampleFirst(element, PropertyId.LineHeight, baseStyle, resolver, animated, transitioned) ?? FrameValue(customFrame, PropertyId.LineHeight);
        if (lineHeight is not null)
        {
            overrides ??= scratch.Overrides;
            lengthContext = FontFrame.Resolve(element, baseStyle, fontPx, baseStyle.FontSizeContext, parentFrame: null, lineHeight, overrides, rootFrame, isRoot, ref customProperties);
            overrides[PropertyId.LineHeight] = lineHeight;
            resolver.LengthContext = lengthContext;
        }

        if (fontSize is not null)
        {
            (overrides ??= scratch.Overrides)[PropertyId.FontSize] = fontSize;
        }

        // The declarations that read an animated custom property, under the
        // animations and transitions of the properties themselves. With an
        // animated font they compute after it, against its lengths and the
        // registered custom properties it resolved (CSS Properties and Values
        // API 1 §2.4), so neither result replaces the other.
        if (customFrame is not null)
        {
            foreach (var (prop, value) in customFrame.Values)
            {
                if (prop is PropertyId.FontSize or PropertyId.FontSizeAdjust or PropertyId.LineHeight)
                {
                    continue;
                }

                (overrides ??= scratch.Overrides)[prop] = lengthContext is { } frameContext && VarDependentOf(baseStyle, prop) is { } dependent
                    // The frame's value stands in for the parent's: a value that
                    // inherits took it, and it does not read this element's font.
                    ? StyleEngine.ComputeFrameValue(dependent, customProperties, element, baseStyle, frameContext, value,
                        ArbitrarySubstitution.IdentifierContext.ForAnimation(Cascade, baseStyle, frameContext, parentFrame?.CustomProperties))
                    : value;
            }
        }

        // currentColor in shadows and colors follows the current sample,
        // regardless of the source order of the keyframe declarations.
        var color = SampleFirst(element, PropertyId.Color, baseStyle, resolver, animated, transitioned)
            ?? FrameValue(customFrame, PropertyId.Color);
        if (color is not null)
        {
            (overrides ??= scratch.Overrides)[PropertyId.Color] = color;
            resolver.CurrentColor = color as CssColor;
        }

        var scopes = baseStyle.NameScopes;
        // Each effect composites over the underlying value: the cascaded
        // value, or the result of the effects before it (Web Animations 1 §5.4).
        foreach (var key in animated)
        {
            // CSS Position 4 §3.4: overlay is set only by the user agent, so
            // author animations lose to its UA !important declarations.
            if (key is not AnimatedProperty.Standard { Id: var prop } || prop is PropertyId.FontSize or PropertyId.FontSizeAdjust or PropertyId.LineHeight or PropertyId.InterpolateSize or PropertyId.Overlay)
            {
                continue;
            }

            if (prop == PropertyId.Color)
            {
                continue;
            }
            var physical = Interpolator.IsSize(prop) ? StyleEngine.PhysicalProperty(baseStyle, prop) : prop;
            resolver.Property = physical;
            var underlying = baseStyle.TryGet(physical, out var value) ? resolver.Endpoint(value) : null;
            var animVal = _animations.Document.Sample(element, null, prop, underlying, resolver.Resolve, out var source);
            if (animVal is null)
            {
                continue;
            }

            if (source is not null && physical is PropertyId.ListStyleType or PropertyId.Content && !ReferenceEquals(underlying, animVal))
            {
                scopes = TreeNameScopes.With(scopes, physical, source.RuleScope);
            }
            (overrides ??= scratch.Overrides)[physical] = Interpolator.SizeResult(animVal);
        }

        for (var i = 0; i < transitioned.Count; i++)
        {
            if (transitioned[i] is not AnimatedProperty.Standard { Id: var prop } || prop is PropertyId.FontSize or PropertyId.FontSizeAdjust or PropertyId.LineHeight)
            {
                continue;
            }

            if (prop == PropertyId.Color)
            {
                continue;
            }
            resolver.Property = prop;
            var transVal = _transitions.GetEffective(element, prop, UsesCurrentColor(prop) ? resolver.ResolveEndpoint : null);
            if (transVal is null)
            {
                continue;
            }

            if (prop is PropertyId.ListStyleType or PropertyId.Content)
            {
                scopes = TreeNameScopes.With(scopes, prop, _transitions.CurrentScope(element, prop));
            }
            (overrides ??= scratch.Overrides)[prop] = Interpolator.SizeResult(transVal);
        }

        var frame = overrides is null && ReferenceEquals(customProperties, baseStyle.CustomProperties)
            ? baseStyle
            : lengthContext is { } context
                ? baseStyle.WithFrameFont(overrides ?? scratch.Overrides, context, baseStyle.FontSizeContext, customProperties)
                : ReferenceEquals(customProperties, baseStyle.CustomProperties)
                    ? baseStyle.WithOverrides(overrides!)
                    : baseStyle.WithFrame(overrides ?? scratch.Overrides, customProperties);
        return frame.WithAnimatedWillChange(_animations.Document.WillChangeProperties(element), scopes);
    }

    private static VarDependent? VarDependentOf(ComputedStyle style, PropertyId property)
    {
        if (style.VarDependents is { } dependents)
        {
            foreach (var dependent in dependents.Properties)
            {
                if (dependent.Property == property)
                {
                    return dependent;
                }
            }
        }

        return null;
    }

    private static CssValue? FrameValue(CustomPropertyFrame? frame, PropertyId property)
        => frame is not null && frame.Values.TryGetValue(property, out var value) ? value : null;

    /// <summary>The frame's value of <paramref name="property"/>: a transition wins over an animation; null when neither runs.</summary>
    private CssValue? SampleFirst(Element element, PropertyId property, ComputedStyle baseStyle, KeyframeValueResolver resolver,
        List<AnimatedProperty> animated, IReadOnlyList<AnimatedProperty> transitioned)
    {
        if (transitioned.Contains(AnimatedProperty.For(property)) && _transitions.GetEffective(element, property) is { } transitionedValue)
        {
            return transitionedValue;
        }

        if (!animated.Contains(AnimatedProperty.For(property)))
        {
            return null;
        }

        resolver.Property = property;
        return _animations.GetEffective(element, property, baseStyle.Get(property), resolver.Resolve);
    }

    /// <summary>
    /// Overlays the CSS and script animation effects that target the
    /// <paramref name="pseudo"/> of <paramref name="element"/> onto its
    /// computed <paramref name="pseudoStyle"/>. Returns
    /// <paramref name="pseudoStyle"/> when none applies.
    /// </summary>
    public ComputedStyle SamplePseudoElement(Element element, PseudoElement pseudo, ComputedStyle pseudoStyle)
        => SamplePseudoElement(element, pseudo, pseudoStyle, StaticStyle(element));

    /// <summary>Samples a pseudo-element while its originating element's
    /// style is available from the current cascade.</summary>
    public ComputedStyle SamplePseudoElement(Element element, PseudoElement pseudo, ComputedStyle pseudoStyle, ComputedStyle? origin)
    {
        ArgumentNullException.ThrowIfNull(element);
        ArgumentNullException.ThrowIfNull(pseudoStyle);
        var selector = pseudo switch
        {
            PseudoElement.Before => "::before",
            PseudoElement.After => "::after",
            PseudoElement.Marker => "::marker",
            PseudoElement.FirstLine => "::first-line",
            PseudoElement.FirstLetter => "::first-letter",
            PseudoElement.Selection => "::selection",
            PseudoElement.GrammarError => "::grammar-error",
            PseudoElement.SpellingError => "::spelling-error",
            PseudoElement.TargetText => "::target-text",
            PseudoElement.SearchText => "::search-text",
            PseudoElement.Placeholder => "::placeholder",
            PseudoElement.Backdrop => "::backdrop",
            PseudoElement.FileSelectorButton => "::file-selector-button",
            PseudoElement.DetailsContent => "::details-content",
            PseudoElement.PickerIcon => "::picker-icon",
            PseudoElement.Checkmark => "::checkmark",
            _ => null,
        };
        if (selector is null)
        {
            return pseudoStyle;
        }

        if (pseudo is PseudoElement.Before or PseudoElement.After or PseudoElement.Marker)
        {
            // Test the static box-generating properties. The animation
            // itself can set display to none at the end of its effect.
            var absent = IsUndisplayed(pseudoStyle) || origin is not null && IsUndisplayed(origin)
                || pseudoStyle.Get(PropertyId.Content) is CssKeyword { Name: "none" }
                || pseudo == PseudoElement.Marker && origin is not null
                    && !CssDisplay.IsListItem(origin.Get(PropertyId.Display));
            ObserveAnimations(element, selector, absent ? null : pseudoStyle);
        }

        var document = _animations.Document;
        if (!document.HasAnimations(element))
        {
            return pseudoStyle;
        }
        var resolver = new KeyframeValueResolver();
        resolver.Reset(Cascade, element, pseudoStyle, pseudoStyle.CustomProperties, origin, pseudo);
        var restricted = PseudoProperties.RestrictedSet(pseudo);
        Dictionary<PropertyId, CssValue>? overrides = null;
        foreach (var key in document.AnimatedProperties(element, selector))
        {
            if (key is not AnimatedProperty.Standard { Id: var prop } || prop == PropertyId.InterpolateSize
                || (restricted != PseudoProperties.Set.None && !PseudoProperties.Allows(restricted, prop)))
            {
                continue;
            }

            var physical = Interpolator.IsSize(prop) ? StyleEngine.PhysicalProperty(pseudoStyle, prop) : prop;
            resolver.Property = physical;
            var underlying = pseudoStyle.TryGet(physical, out var value) ? resolver.Endpoint(value) : null;
            if (document.Sample(element, selector, prop, underlying, resolver.Resolve) is { } sampled)
            {
                (overrides ??= new Dictionary<PropertyId, CssValue>())[physical] = Interpolator.SizeResult(sampled);
            }
        }

        return overrides is null ? pseudoStyle : pseudoStyle.WithOverrides(overrides);
    }

    /// <summary>Cancels CSS animations when the declaration generating
    /// <c>::before</c> or <c>::after</c> no longer matches.</summary>
    public void ForgetGeneratedPseudoElement(Element element, PseudoElement pseudo)
    {
        if (_lastDecls.Count != 0 && pseudo is PseudoElement.Before or PseudoElement.After)
        {
            ObserveAnimations(element, pseudo == PseudoElement.Before ? "::before" : "::after", null);
        }
    }

    private static bool UsesCurrentColor(PropertyId property) => property is PropertyId.BoxShadow or PropertyId.TextShadow
        or PropertyId.Fill or PropertyId.Stroke || (property != PropertyId.Color && PropertyRegistry.IsColorProperty(property));

    private static bool AllowsKeywords(ComputedStyle style, PropertyId property) => Interpolator.IsSize(property)
        && style.Get(PropertyId.InterpolateSize) is CssKeyword { Name: "allow-keywords" };

    private static CssValue PhysicalTransitionProperty(ComputedStyle style, CssValue value)
    {
        if (value is CssValueList list)
        {
            CssValue[]? mapped = null;
            for (var i = 0; i < list.Values.Count; i++)
            {
                var item = list.Values[i];
                var result = PhysicalTransitionProperty(style, item);
                if (!ReferenceEquals(result, item))
                {
                    (mapped ??= list.Values.ToArray())[i] = result;
                }
            }

            return mapped is null ? list : new CssValueList(mapped);
        }

        if (value is CssKeyword keyword && PropertyRegistry.TryGetPropertyId(keyword.Name, out var id)
            && Interpolator.IsSize(id) && StyleEngine.PhysicalProperty(style, id) is var physical && physical != id)
        {
            return new CssKeyword(PropertyRegistry.Name(physical));
        }

        return value;
    }

    /// <summary>True when a script animation in effect targets a
    /// pseudo-element of <paramref name="element"/>, so a frame must rebuild
    /// the element's generated boxes.</summary>
    public bool AnimatesPseudoElement(Element element) => _animations.Document.AnimatesPseudoElement(element);

    /// <summary>
    /// Web Animations 1 §5.3.2 computed keyframes, recomputed on every sample
    /// because they are live: a keyframe value substitutes the element's
    /// current custom properties, then makes its lengths absolute with the
    /// element's own length context, as the cascade does for a declared value.
    /// Font-affecting properties use the parent's metrics, as in the cascade.
    /// </summary>
    private sealed class KeyframeValueResolver
    {
        // A keyframe value without references is the same instance every
        // frame, so its computed form is kept until the context changes.
        private static readonly ConditionalWeakTable<CssValue, ComputedKeyframe> Computed = new();

        private Element _element = null!;
        private StyleEngine? _cascade;
        private PseudoElement? _pseudo;
        private ComputedStyle _style = null!;
        private ComputedStyle? _parent;
        private IReadOnlyDictionary<string, IReadOnlyList<CssComponentValue>> _customProperties = null!;

        public KeyframeValueResolver()
        {
            Resolve = ResolveValue;
            ResolveEndpoint = Endpoint;
        }

        public void Reset(StyleEngine? cascade, Element element, ComputedStyle style,
            IReadOnlyDictionary<string, IReadOnlyList<CssComponentValue>> customProperties, ComputedStyle? parent,
            PseudoElement? pseudo = null)
        {
            _cascade = cascade;
            _pseudo = pseudo;
            _element = element;
            _style = style;
            _parent = parent;
            _customProperties = customProperties;
            CurrentColor = null;
            LengthContext = style.LengthContext;
            Property = default;
        }

        public PropertyId Property { get; set; }

        /// <summary>The context for every property but font-size; the frame's animated font replaces the element's.</summary>
        public CssResolutionContext LengthContext { get; set; } = CssResolutionContext.Default;

        public Func<CssValue, CssValue?> Resolve { get; }

        public Func<CssValue, CssValue?> ResolveEndpoint { get; }

        public CssColor? CurrentColor { get; set; }

        public CssValue Endpoint(CssValue value)
        {
            if (value is CssColorExpression colorExpression)
            {
                var current = Property == PropertyId.Color
                    ? _parent?.GetColor(PropertyId.Color) ?? CssColor.Black
                    : CurrentColor ?? _style.GetColor(PropertyId.Color);
                return colorExpression.Compute(LengthContext, current);
            }
            if (Property is PropertyId.OutlineOffset or PropertyId.OutlineWidth or PropertyId.ColumnRuleWidth
                or PropertyId.BorderTopWidth or PropertyId.BorderRightWidth or PropertyId.BorderBottomWidth or PropertyId.BorderLeftWidth)
            {
                return _style.LineDimension(value);
            }
            if (Property is PropertyId.FontWeight or PropertyId.FontStretch or PropertyId.FontSizeAdjust
                or PropertyId.FontVariationSettings or PropertyId.FontFeatureSettings)
            {
                return Interpolator.FontEndpoint(Property, value, LengthContext, _parent?.Get(PropertyId.FontWeight));
            }
            if (Property == PropertyId.JustifyItems && value is CssKeyword { Name: "legacy" })
            {
                var source = _pseudo is null ? FlatTree.InheritanceParent(_element) : _element;
                return StyleEngine.LegacyJustification(_parent ?? (source is null ? null : _cascade?.Compute(source)));
            }
            if (Property is PropertyId.TextShadow or PropertyId.BoxShadow)
            {
                if (Property == PropertyId.TextShadow)
                {
                    value = CssShadowShape.ComputedTextShadow(value);
                }
                return Interpolator.ShadowEndpoint(value, CurrentColor ?? _style.GetColor(PropertyId.Color));
            }
            if (value is CssKeyword { Name: var name } && (Property == PropertyId.Color || UsesCurrentColor(Property)))
            {
                if (name.Equals("currentcolor", StringComparison.OrdinalIgnoreCase))
                {
                    return Property == PropertyId.Color
                        ? _parent?.GetColor(PropertyId.Color) ?? CssColor.Black
                        : CurrentColor ?? _style.GetColor(PropertyId.Color);
                }
                if (Property == PropertyId.OutlineColor && name == "auto"
                    && _style.Get(PropertyId.OutlineStyle) is not CssKeyword { Name: "auto" })
                {
                    return CurrentColor ?? _style.GetColor(PropertyId.Color);
                }
                if (SystemColors.TryGet(name, LengthContext.DarkColorScheme, out var color))
                {
                    return color;
                }
            }
            return AllowsKeywords(_style, Property) ? Interpolator.SizeEndpoint(value) : value;
        }

        private CssValue? ResolveValue(CssValue value)
        {
            var context = StyleEngine.PropertyContext(Property, LengthContext, _style.FontSizeContext);
            var identifiers = value is CssPendingSubstitution
                ? ArbitrarySubstitution.IdentifierContext.ForAnimation(_cascade, _style, context, _parent?.CustomProperties) : null;
            if (StyleEngine.ResolveKeyframeValue(value, _customProperties, _element, context, identifiers) is not { } substituted)
            {
                return null;
            }

            // A shared keyframe may inherit a different computed value on
            // every target and frame. Resolve before the keyframe cache.
            if (substituted is CssKeyword { Name: "revert-layer" or "revert-rule" })
            {
                return Endpoint(_style.Get(Property));
            }
            if (substituted is CssKeyword { Name: "revert" })
            {
                substituted = _cascade?.RevertAnimationOrigin(_element, _pseudo, Property, _style, _parent, _customProperties)
                    ?? new CssKeyword("unset");
            }
            if (substituted is CssKeyword { Name: "initial" or "inherit" or "unset" } wide)
            {
                var inherits = wide.Name == "inherit" || (wide.Name == "unset" && PropertyRegistry.Inherits(Property));
                return Endpoint(inherits && _parent is not null ? _parent.Get(Property) : PropertyRegistry.InitialValue(Property));
            }

            substituted = TreeCounting.Bind(substituted, _element);
            if (!ReferenceEquals(substituted, value))
            {
                return Endpoint(CssCalcResolver.ResolveProperty(Property, substituted, context));
            }

            if (Computed.TryGetValue(value, out var cached) && cached.Context.Equals(context))
            {
                return Endpoint(cached.Value);
            }

            var computed = CssCalcResolver.ResolveProperty(Property, value, context);
            Computed.AddOrUpdate(value, new ComputedKeyframe(context, computed));
            return Endpoint(computed);
        }

        private sealed record ComputedKeyframe(CssResolutionContext Context, CssValue Value);
    }

    /// <summary>
    /// Records <paramref name="staticStyle"/> as the style the next change to
    /// <paramref name="element"/> transitions from. For a layout that ran without
    /// a frame clock and so never reached <see cref="Compose"/>. No effect once a
    /// style is recorded for the element.
    /// </summary>
    public void RecordInitialStyle(Element element, ComputedStyle staticStyle)
    {
        ArgumentNullException.ThrowIfNull(element);
        ArgumentNullException.ThrowIfNull(staticStyle);
        _beforeChange.TryAdd(element, staticStyle);
    }

    /// <summary>Forget all per-element compositor state for
    /// <paramref name="element"/>. Call on element detachment alongside
    /// <see cref="AnimationEngine.Forget"/> + <see cref="TransitionEngine.Forget"/>.</summary>
    public void Forget(Element element)
    {
        _lastDecls.Remove((element, null));
        _lastDecls.Remove((element, "::marker"));
        _lastDecls.Remove((element, "::before"));
        _lastDecls.Remove((element, "::after"));
        _beforeChange.Remove(element);
        _customFrames.Forget(element);
    }

    /// <summary>Cancels the CSS animations and transitions of each element that has left its document or lies
    /// under an element with display: none, and forgets its compositor state. Such an element has no computed
    /// style, so its CSS animations and transitions end, and nothing here keeps it reachable afterwards.</summary>
    public void ForgetDisconnected()
    {
        _paths.Refresh(_animations.Document);
        List<Element>? gone = null;
        foreach (var element in TrackedElements())
        {
            if (!element.IsConnected || InUndisplayedSubtree(element))
            {
                (gone ??= []).Add(element);
            }
        }

        if (gone is null)
        {
            return;
        }

        foreach (var element in gone)
        {
            _animations.Forget(element);
            _transitions.Forget(element);
            Forget(element);
        }
    }

    // The styles under an element that takes display: none stop computing now, so their
    // animations and transitions end at this style change.
    private void ForgetUndisplayedDescendants(Element hidden)
    {
        List<Element>? gone = null;
        foreach (var element in TrackedElements())
        {
            if (!ReferenceEquals(element, hidden) && hidden.Contains(element))
            {
                (gone ??= []).Add(element);
            }
        }

        foreach (var element in gone ?? [])
        {
            _animations.Forget(element);
            _transitions.Forget(element);
            Forget(element);
        }
    }

    // A host can register an element's CSS animations from its laid-out style without a cascade
    // through this compositor, so the animation engine's elements count too.
    private HashSet<Element> TrackedElements()
        => new(_lastDecls.Keys.Select(static key => key.Element).Concat(_transitions.ActiveElements)
            .Concat(_animations.CssAnimatedElements), ReferenceEqualityComparer.Instance);

    private static bool IsUndisplayed(ComputedStyle style)
        => style.Get(PropertyId.Display) is CssKeyword { Name: var display } && display.Equals("none", StringComparison.OrdinalIgnoreCase);

    // The ancestors' last static styles: a subtree under display: none computes no styles, so its
    // own records are older than the ancestor's.
    private bool InUndisplayedSubtree(Element element)
    {
        for (var ancestor = FlatTree.InheritanceParent(element); ancestor is not null; ancestor = FlatTree.InheritanceParent(ancestor))
        {
            if (_beforeChange.TryGetValue(ancestor, out var style) && IsUndisplayed(style)
                && _transitions.GetTransition(ancestor, PropertyId.Display) is null)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Reset all per-element state — primarily for tests.</summary>
    public void Reset()
    {
        _lastDecls.Clear();
        _beforeChange.Clear();
        _customFrames.Reset();
    }

    /// <summary>
    /// Turn the cascaded Animation* longhand values into one
    /// <see cref="AnimationDeclaration"/> per layer. Parallel longhand lists
    /// shorter than <c>animation-name</c> cycle from the start
    /// (CSS Animations 1 §4.1). Layers with <c>animation-name: none</c> are
    /// skipped.
    /// </summary>
    public static IReadOnlyList<AnimationDeclaration> BuildDeclarations(ComputedStyle style)
        => BuildDeclarations(style, null, null, null);

    private static IReadOnlyList<AnimationDeclaration> BuildDeclarations(ComputedStyle style, AnimationEngine? animations, Element? owner, string? pseudo)
    {
        var names = AsList(style.Get(PropertyId.AnimationName));
        if (names.Count == 0)
        {
            return Array.Empty<AnimationDeclaration>();
        }

        var durations = AsList(style.Get(PropertyId.AnimationDuration));
        var delays = AsList(style.Get(PropertyId.AnimationDelay));
        var timings = AsList(style.Get(PropertyId.AnimationTimingFunction));
        var iterations = AsList(style.Get(PropertyId.AnimationIterationCount));
        var directions = AsList(style.Get(PropertyId.AnimationDirection));
        var fills = AsList(style.Get(PropertyId.AnimationFillMode));
        var playStates = AsList(style.Get(PropertyId.AnimationPlayState));
        var compositions = AsList(style.Get(PropertyId.AnimationComposition));

        var result = new List<AnimationDeclaration>(names.Count);
        var scope = style.NameScopes?.Animation;
        for (var i = 0; i < names.Count; i++)
        {
            var name = NameOf(names[i]);
            // The animation starts when both the declaration and @keyframes
            // exist. A missing rule still occupies its list position.
            if (name is null || animations is not null && !animations.CanPlay(owner!, pseudo, name, scope))
            {
                continue;
            }

            result.Add(new AnimationDeclaration(
                name,
                TimeMs(Pick(durations, i)),
                TimeMs(Pick(delays, i)),
                ParseTimingFunction(Pick(timings, i)),
                IterationCount(Pick(iterations, i)),
                Direction(Pick(directions, i)),
                FillMode(Pick(fills, i)),
                PlayState(Pick(playStates, i)))
            {
                QuotedName = names[i] is CssString,
                NameScope = scope,
                Composition = Pick(compositions, i) switch
                {
                    CssKeyword { Name: "add" } => WebAnimations.CompositeOperation.Add,
                    CssKeyword { Name: "accumulate" } => WebAnimations.CompositeOperation.Accumulate,
                    _ => WebAnimations.CompositeOperation.Replace,
                },
            });
        }
        return result;
    }

    // False for the initial `transition`, so most elements skip the per-property diff.
    private static bool DeclaresTimedTransition(ComputedStyle style)
        => HasNonZeroTime(style, PropertyId.TransitionDuration) || HasNonZeroTime(style, PropertyId.TransitionDelay);

    private static bool HasNonZeroTime(ComputedStyle style, PropertyId property)
    {
        if (!style.TryGet(property, out var value))
        {
            return false;
        }

        if (value is not CssValueList list)
        {
            return TimeMs(value) != 0;
        }

        foreach (var item in list.Values)
        {
            if (TimeMs(item) != 0)
            {
                return true;
            }
        }

        return false;
    }

    private static bool DeclsEqual(IReadOnlyList<AnimationDeclaration> a, IReadOnlyList<AnimationDeclaration> b)
    {
        if (a.Count != b.Count)
        {
            return false;
        }

        for (var i = 0; i < a.Count; i++)
        {
            if (!a[i].Equals(b[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static IReadOnlyList<CssValue> AsList(CssValue value)
        => value is CssValueList list
            ? list.Values.Where(v => v is not CssKeyword { Name: "" }).ToList()
            : new[] { value };

    private static CssValue Pick(IReadOnlyList<CssValue> list, int i)
        => list.Count == 0 ? new CssKeyword("initial") : list[i % list.Count];

    private static string? NameOf(CssValue v) => v switch
    {
        CssKeyword { Name: "none" } => null,
        CssKeyword k => k.Ident,
        CssString s => s.Value,
        _ => null,
    };

    private static double TimeMs(CssValue v) => v switch
    {
        CssTime t => t.InSeconds * 1000d,
        CssDimension d when d.Unit == "s" => d.Value * 1000d,
        CssDimension d when d.Unit == "ms" => d.Value,
        CssNumber n => n.Value,
        _ => 0d,
    };

    private static double IterationCount(CssValue v) => v switch
    {
        CssNumber n => n.Value,
        CssKeyword { Name: "infinite" } => double.PositiveInfinity,
        _ => 1d,
    };

    private static AnimationDirection Direction(CssValue v) => v switch
    {
        CssKeyword { Name: "reverse" } => AnimationDirection.Reverse,
        CssKeyword { Name: "alternate" } => AnimationDirection.Alternate,
        CssKeyword { Name: "alternate-reverse" } => AnimationDirection.AlternateReverse,
        _ => AnimationDirection.Normal,
    };

    private static AnimationFillMode FillMode(CssValue v) => v switch
    {
        CssKeyword { Name: "forwards" } => AnimationFillMode.Forwards,
        CssKeyword { Name: "backwards" } => AnimationFillMode.Backwards,
        CssKeyword { Name: "both" } => AnimationFillMode.Both,
        _ => AnimationFillMode.None,
    };

    private static AnimationPlayState PlayState(CssValue v) => v switch
    {
        CssKeyword { Name: "paused" } => AnimationPlayState.Paused,
        _ => AnimationPlayState.Running,
    };

    private static TimingFunction ParseTimingFunction(CssValue v) => TimingFunction.FromCss(v);
}
