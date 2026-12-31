// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Css.Cascade;
using Starling.Css.Parser;
using Starling.Css.Properties;
using Starling.Css.PropertiesValues;
using Starling.Css.Tokenizer;
using Starling.Css.Values;
using Starling.Dom;

namespace Starling.Css.Animations;

/// <summary>
/// The custom properties of one element for one frame, where an animation or
/// transition changes a custom property on the element or an ancestor, and
/// the values of the declarations that read them.
/// </summary>
internal sealed class CustomPropertyFrame(
    ComputedStyle staticStyle,
    IReadOnlyDictionary<string, IReadOnlyList<CssComponentValue>> customProperties,
    IReadOnlyList<string> inheritedChanges,
    IReadOnlyDictionary<PropertyId, CssValue> values)
{
    /// <summary>The cascade's style the frame was computed from.</summary>
    public ComputedStyle Static { get; } = staticStyle;

    public IReadOnlyDictionary<string, IReadOnlyList<CssComponentValue>> CustomProperties { get; } = customProperties;

    /// <summary>The changed custom properties that children inherit.</summary>
    public IReadOnlyList<string> InheritedChanges { get; } = inheritedChanges;

    /// <summary>The frame's values of the properties that read a changed custom property, or inherit one that does.</summary>
    public IReadOnlyDictionary<PropertyId, CssValue> Values { get; } = values;

    /// <summary>True when a child may inherit something from this frame.</summary>
    public bool Propagates { get; } = inheritedChanges.Count > 0 || values.Keys.Any(PropertyRegistry.Inherits);

    public bool AffectsLayout
    {
        get
        {
            foreach (var property in Values.Keys)
            {
                if (PropertyRegistry.AffectsLayout(property))
                {
                    return true;
                }
            }

            return false;
        }
    }
}

/// <summary>
/// Computes the <see cref="CustomPropertyFrame"/>s of a document for the
/// current animation time. A frame starts at each element that animates or
/// transitions a custom property and follows inheritance down the tree only
/// while a child inherits a changed value, so the work is proportional to the
/// elements an animated custom property reaches (CSS Properties and Values
/// API 1 §2.6, CSS Variables 1 §2).
/// </summary>
internal sealed class CustomPropertyFrames
{
    private readonly AnimationEngine _animations;
    private readonly TransitionEngine _transitions;
    private readonly Func<Element, ComputedStyle?> _staticStyle;
    private readonly Func<Element, ComputedStyle, CssResolutionContext?> _frameFont;
    private readonly Dictionary<Element, CustomPropertyFrame> _frames = new(ReferenceEqualityComparer.Instance);
    private (double Now, int Version) _computedAt = (double.NaN, -1);

    // A missing keyframe takes the underlying value. A keyframe that computes
    // to the guaranteed-invalid value instead masks the underlying value.
    private static readonly CssCustomPropertyValue Invalid = new([new CssTokenValue(new CssToken(CssTokenType.Ident, "initial"))]);

    internal StyleEngine? Cascade { get; set; }

    /// <summary>Frames of the custom properties that <paramref name="animations"/> and <paramref name="transitions"/> animate.</summary>
    /// <param name="animations">The document's animations.</param>
    /// <param name="transitions">The document's transitions.</param>
    /// <param name="staticStyle">An element's computed style without animations, or null when it has none.</param>
    /// <param name="frameFont">The length context an element's font gives it in this frame, or null when it is the cascade's.</param>
    public CustomPropertyFrames(
        AnimationEngine animations,
        TransitionEngine transitions,
        Func<Element, ComputedStyle?> staticStyle,
        Func<Element, ComputedStyle, CssResolutionContext?> frameFont)
    {
        _animations = animations;
        _transitions = transitions;
        _staticStyle = staticStyle;
        _frameFont = frameFont;
    }

    /// <summary>The frame of <paramref name="element"/>, or null when no animated custom property reaches it.</summary>
    public CustomPropertyFrame? For(Element element)
    {
        EnsureCurrent();
        if (_frames.Count == 0)
        {
            return null;
        }

        var parent = FlatTree.InheritanceParent(element);
        _frames.TryGetValue(element, out var frame);
        if (_staticStyle(element) is not { } staticStyle)
        {
            return frame;
        }

        if (frame is not null && ReferenceEquals(frame.Static, staticStyle))
        {
            return frame;
        }

        // The cascade restyled the element since the frame was computed, or a
        // child joined an element whose frame it inherits from.
        CustomPropertyFrame? parentFrame = null;
        if (frame is null && !(parent is not null && _frames.TryGetValue(parent, out parentFrame) && parentFrame.Propagates))
        {
            return null;
        }

        if (parent is not null && parentFrame is null)
        {
            _frames.TryGetValue(parent, out parentFrame);
        }

        var parentStatic = parent is null ? null : _staticStyle(parent);
        frame = Compute(element, staticStyle, parentFrame, parentStatic);
        if (frame is null)
        {
            _frames.Remove(element);
        }
        else
        {
            _frames[element] = frame;
        }

        return frame;
    }

    /// <summary>The frames of this clock and these animations, by element.</summary>
    public IReadOnlyDictionary<Element, CustomPropertyFrame> Frames()
    {
        EnsureCurrent();
        return _frames;
    }

    /// <summary>The elements whose frame changes a property that moves geometry.</summary>
    public IEnumerable<Element> LayoutTargets()
    {
        EnsureCurrent();
        foreach (var (element, frame) in _frames)
        {
            if (frame.AffectsLayout)
            {
                yield return element;
            }
        }
    }

    public void Forget(Element element) => _frames.Remove(element);

    public void Reset()
    {
        _frames.Clear();
        _computedAt = (double.NaN, -1);
    }

    private void EnsureCurrent()
    {
        var document = _animations.Document;
        var key = (document.Now, document.ChangeVersion);
        if (key == _computedAt)
        {
            return;
        }

        _computedAt = key;
        _frames.Clear();
        List<(int Depth, Element Element)>? roots = null;
        foreach (var element in document.Targets)
        {
            if (document.AnimatesCustomProperty(element))
            {
                (roots ??= []).Add((Depth(element), element));
            }
        }

        if (roots is null)
        {
            return;
        }

        // An ancestor's frame comes first, so a descendant reads it.
        roots.Sort(static (a, b) => a.Depth.CompareTo(b.Depth));
        foreach (var (_, element) in roots)
        {
            if (_frames.ContainsKey(element))
            {
                continue;
            }

            var parent = FlatTree.InheritanceParent(element);
            CustomPropertyFrame? parentFrame = null;
            if (parent is not null)
            {
                _frames.TryGetValue(parent, out parentFrame);
            }

            Visit(element, parentFrame, parent is null ? null : _staticStyle(parent));
        }
    }

    private static int Depth(Element element)
    {
        var depth = 0;
        for (var e = FlatTree.InheritanceParent(element); e is not null; e = FlatTree.InheritanceParent(e))
        {
            depth++;
        }

        return depth;
    }

    private void Visit(Element element, CustomPropertyFrame? parentFrame, ComputedStyle? parentStatic)
    {
        if (_staticStyle(element) is not { } staticStyle
            || Compute(element, staticStyle, parentFrame, parentStatic) is not { } frame)
        {
            return;
        }

        _frames[element] = frame;
        if (!frame.Propagates)
        {
            return;
        }

        foreach (var child in FlatTree.Children(element))
        {
            if (child is Element childElement)
            {
                Visit(childElement, frame, staticStyle);
            }
        }
    }

    private CustomPropertyFrame? Compute(Element element, ComputedStyle staticStyle, CustomPropertyFrame? parentFrame, ComputedStyle? parentStatic)
    {
        var registrations = staticStyle.Registrations;
        var staticCustom = staticStyle.CustomProperties;
        var dependents = staticStyle.VarDependents;

        // Changed values the element inherits: its value is the parent's.
        Dictionary<string, IReadOnlyList<CssComponentValue>>? changes = null;
        if (parentFrame is not null && parentStatic is not null)
        {
            foreach (var name in parentFrame.InheritedChanges)
            {
                // An absent entry on both elements inherits the parent's first
                // animated value, unless the child explicitly invalidated it.
                staticCustom.TryGetValue(name, out var own);
                parentStatic.CustomProperties.TryGetValue(name, out var parentValue);
                if (!ReferenceEquals(own, parentValue)
                    || dependents?.DeclaredCustomProperties?.TryGetValue(name, out var declaration) == true
                        && PropertyRegistry.CssWideKeyword(declaration) is not ("inherit" or "unset"))
                {
                    continue;
                }

                (changes ??= new(StringComparer.Ordinal))[name] = parentFrame.CustomProperties.TryGetValue(name, out var frameValue)
                    ? frameValue
                    : Invalid.Tokens;
            }
        }

        var inheritedMap = parentFrame?.CustomProperties ?? parentStatic?.CustomProperties ?? EmptyCustomProperties;
        var animated = SampleOwn(element, staticStyle, inheritedMap);

        Dictionary<PropertyId, CssValue>? values = null;
        if (parentFrame is not null && dependents is not null)
        {
            foreach (var property in dependents.Inherited)
            {
                if (parentFrame.Values.TryGetValue(property, out var value))
                {
                    (values ??= [])[property] = value;
                }
            }
        }

        if (changes is null && animated is null && values is null)
        {
            return null;
        }

        var identifiers = ArbitrarySubstitution.IdentifierContext.ForAnimation(Cascade, staticStyle, staticStyle.LengthContext, inheritedMap);
        IReadOnlyDictionary<string, IReadOnlyList<CssComponentValue>> custom;
        IEnumerable<string> candidates;
        if (dependents?.DeclaredCustomProperties is { } declared && (animated is not null || ReadsAny(declared, changes)))
        {
            // The element's own references resolve again against the frame's values.
            var redeclared = new Dictionary<string, IReadOnlyList<CssComponentValue>>(declared, StringComparer.Ordinal);
            if (animated is not null)
            {
                foreach (var (name, value) in animated)
                {
                    redeclared[name] = value;
                }
            }

            custom = CustomPropertyCascade.Compute(inheritedMap, redeclared, registrations, element, identifiers);
            custom = CustomPropertyCascade.ComputeRegistered(custom, inheritedMap, registrations, staticStyle.LengthContext, element.OwnerDocument?.BaseUrl);
            candidates = Union(declared.Keys, changes?.Keys, animated?.Keys);
        }
        else
        {
            var merged = changes ?? new Dictionary<string, IReadOnlyList<CssComponentValue>>(StringComparer.Ordinal);
            if (animated is not null)
            {
                foreach (var (name, value) in animated)
                {
                    merged[name] = value;
                }
            }

            // Typed values already computed for interpolation. Resolve the
            // discrete references together, including cycles across tracks.
            custom = CustomPropertyCascade.Compute(staticCustom, merged, ComputedStyle.NoRegistrations, element, identifiers);
            candidates = merged.Keys;
        }

        HashSet<string>? changed = null;
        List<string>? inheritedChanges = null;
        foreach (var name in candidates)
        {
            custom.TryGetValue(name, out var frameValue);
            staticCustom.TryGetValue(name, out var staticValue);
            if (frameValue is null ? staticValue is null : staticValue is not null && ComputedStyle.SameComponents(frameValue, staticValue))
            {
                continue;
            }

            if ((changed ??= new(StringComparer.Ordinal)).Add(name)
                && !(registrations.TryGetValue(name, out var registration) && !registration.Inherits))
            {
                (inheritedChanges ??= []).Add(name);
            }
        }

        if (changed is not null && dependents is not null)
        {
            IReadOnlyDictionary<string, IReadOnlyList<CssComponentValue>>? untainted = null;
            foreach (var dependent in dependents.Properties)
            {
                if (VarReferences.ReadsAny(dependent.References, changed))
                {
                    var parentValue = parentFrame is not null && parentFrame.Values.TryGetValue(dependent.Property, out var fromFrame)
                        ? fromFrame
                        : parentStatic?.Get(dependent.Property);
                    // CSS Variables 1 §3. Animation and transition controls
                    // use var() fallbacks for directly or indirectly animated values.
                    var inputs = dependent.Property is >= PropertyId.TransitionProperty and <= PropertyId.AnimationRangeEnd
                        ? untainted ??= WithoutAnimatedValues(custom, changed)
                        : custom;
                    (values ??= [])[dependent.Property] = StyleEngine.ComputeFrameValue(dependent, inputs, element, staticStyle, staticStyle.LengthContext, parentValue, identifiers);
                }
            }
        }

        if (changed is null && values is null)
        {
            return null;
        }

        return new CustomPropertyFrame(
            staticStyle,
            custom,
            (IReadOnlyList<string>?)inheritedChanges ?? [],
            (IReadOnlyDictionary<PropertyId, CssValue>?)values ?? EmptyValues);
    }

    private static Dictionary<string, IReadOnlyList<CssComponentValue>> WithoutAnimatedValues(
        IReadOnlyDictionary<string, IReadOnlyList<CssComponentValue>> custom, HashSet<string> changed)
    {
        var untainted = new Dictionary<string, IReadOnlyList<CssComponentValue>>(custom.Count, StringComparer.Ordinal);
        foreach (var (name, value) in custom)
        {
            if (!changed.Contains(name))
            {
                untainted[name] = value;
            }
        }

        return untainted;
    }

    /// <summary>The value of <paramref name="key"/> that the effects through
    /// <paramref name="last"/> give <paramref name="element"/>, computed as a
    /// frame computes it; null when the element has no style or no effect
    /// sets the property.</summary>
    internal IReadOnlyList<CssComponentValue>? SampleThrough(WebAnimations.WebAnimation last, Element element, AnimatedProperty.Custom key)
    {
        if (_staticStyle(element) is not { } staticStyle)
        {
            return null;
        }

        var parent = FlatTree.InheritanceParent(element);
        var inherited = (parent is null ? null : _staticStyle(parent))?.CustomProperties ?? EmptyCustomProperties;
        var resolver = new CustomKeyframeResolver(element, staticStyle, inherited, key.Name, _frameFont(element, staticStyle) ?? staticStyle.LengthContext, Cascade);
        var value = _animations.Document.SampleThrough(last, element, key, resolver.Underlying(), resolver.Resolve);
        return ReferenceEquals(value, Invalid) ? null : Tokens(value);
    }

    // The element's animated and transitioning custom properties; a
    // transition wins over an animation (CSS Transitions 1 §3).
    private Dictionary<string, IReadOnlyList<CssComponentValue>>? SampleOwn(
        Element element,
        ComputedStyle staticStyle,
        IReadOnlyDictionary<string, IReadOnlyList<CssComponentValue>> inheritedMap)
    {
        Dictionary<string, IReadOnlyList<CssComponentValue>>? sampled = null;
        CssResolutionContext? context = null;
        foreach (var key in _animations.ActiveProperties(element))
        {
            if (key is not AnimatedProperty.Custom custom || _transitions.GetTransition(element, key) is not null)
            {
                continue;
            }

            // Keyframe values compute against the font the frame animates
            // (CSS Values 4 §6.1.1), before they interpolate.
            context ??= _frameFont(element, staticStyle) ?? staticStyle.LengthContext;
            var resolver = new CustomKeyframeResolver(element, staticStyle, inheritedMap, custom.Name, context, Cascade, deferDiscrete: true);
            var underlying = resolver.Underlying();
            var value = underlying is null
                ? _animations.GetEffective(element, key, resolver.Resolve)
                : _animations.GetEffective(element, key, underlying, resolver.Resolve);
            if (Tokens(value) is { } tokens)
            {
                (sampled ??= new(StringComparer.Ordinal))[custom.Name] = tokens;
            }
        }

        foreach (var key in _transitions.ActiveProperties(element))
        {
            if (key is AnimatedProperty.Custom custom && Tokens(_transitions.GetEffective(element, key)) is { } tokens)
            {
                (sampled ??= new(StringComparer.Ordinal))[custom.Name] = tokens;
            }
        }

        return sampled;
    }

    private static IReadOnlyList<CssComponentValue>? Tokens(CssValue? value) => value switch
    {
        RegisteredPropertyValue registered => registered.Tokens,
        CssCustomPropertyValue custom => custom.Tokens,
        _ => null,
    };

    private static bool ReadsAny(
        IReadOnlyDictionary<string, IReadOnlyList<CssComponentValue>> declared,
        Dictionary<string, IReadOnlyList<CssComponentValue>>? changes)
    {
        if (changes is null)
        {
            return false;
        }

        foreach (var value in declared.Values)
        {
            foreach (var reference in VarReferences.Of(value))
            {
                if (changes.ContainsKey(reference))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static HashSet<string> Union(IEnumerable<string> first, IEnumerable<string>? second, IEnumerable<string>? third)
    {
        var all = new HashSet<string>(first, StringComparer.Ordinal);
        if (second is not null)
        {
            all.UnionWith(second);
        }

        if (third is not null)
        {
            all.UnionWith(third);
        }

        return all;
    }

    private static readonly IReadOnlyDictionary<string, IReadOnlyList<CssComponentValue>> EmptyCustomProperties =
        new Dictionary<string, IReadOnlyList<CssComponentValue>>(StringComparer.Ordinal);

    private static readonly IReadOnlyDictionary<PropertyId, CssValue> EmptyValues = new Dictionary<PropertyId, CssValue>();

    /// <summary>
    /// Web Animations 1 §5.3.2 computed keyframes of a custom property: a
    /// keyframe value substitutes the element's custom properties, where a
    /// reference cycle through the animated property makes it invalid at
    /// computed-value time, and a registered property's value then computes
    /// by its syntax.
    /// </summary>
    private sealed class CustomKeyframeResolver
    {
        // A keyframe value without references computes the same every frame
        // while the element's length context holds.
        private static readonly ConditionalWeakTable<CssValue, ComputedKeyframe> Computed = new();

        private readonly Element _element;
        private readonly ComputedStyle _style;
        private readonly IReadOnlyDictionary<string, IReadOnlyList<CssComponentValue>> _inherited;
        private readonly string _name;
        private readonly CssResolutionContext _context;
        private readonly CustomPropertyRegistration? _registration;
        private readonly StyleEngine? _cascade;
        private readonly bool _deferDiscrete;

        public CustomKeyframeResolver(
            Element element,
            ComputedStyle style,
            IReadOnlyDictionary<string, IReadOnlyList<CssComponentValue>> inherited,
            string name,
            CssResolutionContext context,
            StyleEngine? cascade,
            bool deferDiscrete = false)
        {
            _element = element;
            _style = style;
            _inherited = inherited;
            _name = name;
            _context = context;
            _cascade = cascade;
            _deferDiscrete = deferDiscrete;
            style.Registrations.TryGetValue(name, out _registration);
            Resolve = ResolveValue;
        }

        public Func<CssValue, CssValue?> Resolve { get; }

        /// <summary>The element's own value, which a keyframe missing at offset 0 or 1 takes.</summary>
        public CssValue? Underlying()
        {
            if (!_style.CustomProperties.TryGetValue(_name, out var value))
            {
                return null;
            }

            return ComputedValue(value);
        }

        private CssValue ComputedValue(IReadOnlyList<CssComponentValue> value)
            => _registration is { Syntax.IsUniversal: false } registration
                ? Typed.GetValue(value, v => new RegisteredPropertyValue(v, registration.Syntax))
                : new CssCustomPropertyValue(value);

        // The underlying value's list is the same object every frame, so its typed form is too.
        private static readonly ConditionalWeakTable<IReadOnlyList<CssComponentValue>, RegisteredPropertyValue> Typed = new();

        private CssValue? ResolveValue(CssValue value)
        {
            if (value is not CssCustomPropertyValue keyframe)
            {
                return value;
            }

            var context = _context;
            var tokens = keyframe.Tokens;
            var wide = PropertyRegistry.CssWideKeyword(tokens);
            if (wide == "revert" && _cascade is not null)
            {
                tokens = _cascade.RevertCustomAnimationOrigin(_element, _name);
                wide = PropertyRegistry.CssWideKeyword(tokens);
            }
            if (wide is { } keyword)
            {
                if (keyword is "revert-layer" or "revert-rule")
                {
                    return Underlying() ?? Invalid;
                }
                var resolved = CustomPropertyCascade.ResolveKeyword(keyword, _name, _registration, _inherited);
                return resolved is null ? Invalid : ComputedValue(resolved);
            }
            if (_deferDiscrete && _registration is null)
            {
                return ReferenceEquals(tokens, keyframe.Tokens) ? value : new CssCustomPropertyValue(tokens);
            }
            var substitutes = CssValueParser.ContainsSubstitutionFunction(tokens);
            if (!substitutes && _registration is { Syntax.IsUniversal: false })
            {
                tokens = TreeCounting.BindTokens(CssRandom.Index(tokens, _name), _element);
            }
            var cacheable = !substitutes && ReferenceEquals(tokens, keyframe.Tokens);
            if (cacheable && Computed.TryGetValue(value, out var cached) && cached.Context.Equals(context)
                && ReferenceEquals(cached.Registration, _registration))
            {
                return cached.Value;
            }

            if (substitutes)
            {
                if (CustomPropertyCascade.ResolveAnimated(
                    _name, tokens, _style.CustomProperties, _style.VarDependents?.DeclaredCustomProperties, _inherited, _style.Registrations, _element,
                    ArbitrarySubstitution.IdentifierContext.ForAnimation(_cascade, _style, context, _inherited)) is not { } resolved)
                {
                    return null;
                }

                tokens = resolved;
            }

            CssValue? computed;
            if (_registration is not { Syntax.IsUniversal: false } registration)
            {
                computed = ReferenceEquals(tokens, keyframe.Tokens) ? value : new CssCustomPropertyValue(tokens);
            }
            else if (!registration.Syntax.Matches(tokens))
            {
                computed = null;
            }
            else
            {
                computed = new RegisteredPropertyValue(registration.Syntax.Compute(tokens, context, _element.OwnerDocument?.BaseUrl), registration.Syntax);
            }

            if (cacheable)
            {
                Computed.AddOrUpdate(value, new ComputedKeyframe(context, _registration, computed));
            }

            return computed;
        }

        private sealed record ComputedKeyframe(CssResolutionContext Context, CustomPropertyRegistration? Registration, CssValue? Value);
    }
}
