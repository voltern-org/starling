using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Starling.Css.Animations;
using Starling.Css.CounterStyle;
using Starling.Css.FontLoading;
using Starling.Css.Media;
using Starling.Css.Parser;
using Starling.Css.Properties;
using Starling.Css.Selectors;
using Starling.Css.Svg;
using Starling.Css.Tokenizer;
using Starling.Css.Transforms;
using Starling.Css.UserAgent;
using Starling.Css.Values;
using Starling.Dom;

namespace Starling.Css.Cascade;

public sealed partial class StyleEngine
{
    /// <summary>Page-owned hover and focus state used when a caller supplies no context.</summary>
    public SelectorMatchContext? InteractionContext { get; set; }

    // Every registered sheet, in add order. The name registries (@keyframes,
    // @counter-style, @property) read all of them.
    private readonly List<(StyleSheet Sheet, LayerOrder Layers, ShadowRoot? Scope)> _sheets = [];

    // Sheets with no scope root: user agent and user sheets, which apply in
    // every tree, and author sheets of the document tree.
    private readonly List<StyleSheet> _documentSheets = [];
    private readonly Dictionary<ShadowRoot, ShadowScope> _shadowScopes = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<StyleOrigin, LayerOrder> _layerOrders = new();
    private readonly Dictionary<StyleSheet, SheetIndex> _sheetIndexes
        = new(ReferenceEqualityComparer.Instance);
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger _log;
    private MediaContext _mediaContext = MediaContext.Default;

    // @media results under _mediaContext. A result depends on the context
    // alone, so one evaluation serves every element. The MediaContext setter
    // replaces this cache whenever it replaces the context.
    private ConcurrentDictionary<MediaQueryList, bool> _mediaMatches = new(ReferenceEqualityComparer.Instance);
    private static readonly IReadOnlyDictionary<string, IReadOnlyList<CssComponentValue>> s_emptyCustomProperties
        = new Dictionary<string, IReadOnlyList<CssComponentValue>>(StringComparer.Ordinal);

    // True when any active stylesheet uses :has() or :empty — selectors whose
    // match for an element depends on its descendants/emptiness, so a child
    // insert/remove can restyle ancestors or the parent itself, anywhere in the
    // tree. Incremental structural layout then can't localize and falls back to
    // a full rebuild. (Sibling combinators and positional pseudos like
    // :nth-child only restyle within the changed parent's children, which the
    // structural reconciler handles by re-cascading that subtree.)
    private bool _structuralRebuildSensitive;
    private bool _hasStyleQueries;
    private bool _usesAttr;
    private bool _hasMediaKeyframes;
    private bool _hasMediaLayers;

    /// <summary>Whether a child insert/remove can change the cascade outside the
    /// changed parent's own subtree (because some selector uses <c>:has()</c> or
    /// <c>:empty</c>). When true, incremental structural layout falls back to a
    /// full rebuild.</summary>
    public bool StructuralChangeNeedsFullRebuild => _structuralRebuildSensitive;

    private readonly HashSet<string> _referencedAttributes = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The attribute names this engine's styles read: each name in an attribute selector
    /// (<c>[attr]</c>, <c>[attr=v]</c>, …, recursing into <c>:is/:where/:not/:has</c>) or an
    /// <c>attr()</c> function, in every attached stylesheet whether or not its conditions hold, and
    /// in each inline style the engine has cascaded. A DOM write to one of these can change the
    /// cascade. The set is live and only grows.</summary>
    public IReadOnlySet<string> ReferencedAttributeNames => _referencedAttributes;

    // Merged from the sheet indexes on first use after a sheet change.
    private SelectorDependencies? _dependencies;

    private SelectorDependencies Dependencies
    {
        get
        {
            if (_dependencies is null)
            {
                var merged = new SelectorDependencies();
                foreach (var index in _sheetIndexes.Values)
                {
                    merged.UnionWith(index.Dependencies);
                }
                if (_sheetIndexes.ContainsKey(s_userAgentSheet))
                {
                    merged.UnionWith(IndexFor(s_tableContextSheet, _loggerFactory).Dependencies);
                    merged.UnionWith(IndexFor(s_listOptionSheet, _loggerFactory).Dependencies);
                    merged.UnionWith(IndexFor(s_baseOptionSheet, _loggerFactory).Dependencies);
                }

                _dependencies = merged;
            }

            return _dependencies;
        }
    }

    /// <summary>The elements whose style can change when the attribute
    /// <paramref name="name"/> of <paramref name="element"/> changes from
    /// <paramref name="oldValue"/> (null when absent) to its current value,
    /// through selectors alone. An attribute a pseudo-class reads reaches the
    /// document. An <c>attr()</c> value can read any attribute of its element,
    /// and an SVG presentation attribute is a declaration of its element.
    /// Box building and layout read other attributes, such as an <c>li</c>
    /// element's <c>value</c>, which the caller must handle.</summary>
    public StyleChangeReach AttributeChangeReach(Element element, string name, string? oldValue)
    {
        ArgumentNullException.ThrowIfNull(element);
        ArgumentNullException.ThrowIfNull(name);
        var reach = Dependencies.AttributeChangeReach(element, name, oldValue);
        if (reach == StyleChangeReach.None
            && (IsPresentationAttribute(element, name)
                || _usesAttr
                || Cssom.InlineStyleDeclaration.ReadsAttributes(element)))
        {
            return StyleChangeReach.Subtree;
        }

        return reach;
    }

    /// <summary>The elements whose style can change through <c>:has()</c> when
    /// <paramref name="child"/> is inserted under or removed from
    /// <paramref name="parent"/>. <see cref="StyleChangeReach.Subtree"/>: no
    /// <c>:has()</c> match changes. <see cref="StyleChangeReach.ParentSubtree"/>:
    /// only the parent's matches can change, which restyles the parent's
    /// parent's subtree. Pass <paramref name="child"/>'s subtree as it was at
    /// the change. Apart from <c>:has()</c>, a child list change restyles at
    /// most <paramref name="parent"/>'s subtree, plus the parent's parent's
    /// subtree when <see cref="UsesEmpty"/> and the parent's emptiness
    /// changed.</summary>
    public StyleChangeReach ChildListChangeReach(Node parent, Node child)
    {
        ArgumentNullException.ThrowIfNull(parent);
        ArgumentNullException.ThrowIfNull(child);
        return Dependencies.ChildListChangeReach(parent, child, interactive: InteractionContext is not null);
    }

    /// <summary>The elements whose style can change when an element starts or
    /// stops matching <c>:defined</c>.</summary>
    public StyleChangeReach DefinedChangeReach() => Dependencies.PseudoClassChangeReach("defined");

    /// <summary>True when some rule matches on a control's value, so a value change can restyle an element.</summary>
    public bool ReadsFormValue => Dependencies.ReadsFormValue;

    /// <summary>The elements whose style can change when an element starts or
    /// stops matching <paramref name="pseudoClass"/>.</summary>
    public StyleChangeReach StatePseudoClassChangeReach(ElementStatePseudoClass pseudoClass) => pseudoClass switch
    {
        ElementStatePseudoClass.State => Dependencies.PseudoClassChangeReach("state"),
        ElementStatePseudoClass.PopoverOpen => Dependencies.PseudoClassChangeReach("popover-open"),
        ElementStatePseudoClass.Modal => Dependencies.PseudoClassChangeReach("modal"),
        ElementStatePseudoClass.Fullscreen => Dependencies.PseudoClassChangeReach("fullscreen"),
        ElementStatePseudoClass.Checked => Dependencies.PseudoClassChangeReach("checked"),
        ElementStatePseudoClass.Open => Dependencies.PseudoClassChangeReach("open"),
        ElementStatePseudoClass.Indeterminate => Dependencies.PseudoClassChangeReach("indeterminate"),
        ElementStatePseudoClass.Validity => Dependencies.ValidityChangeReach(),
        ElementStatePseudoClass.FormValue => Dependencies.FormValueChangeReach(),
        ElementStatePseudoClass.Focus => Dependencies.FocusChangeReach(),
        ElementStatePseudoClass.Target => Dependencies.UsesPseudoClass("target-within")
            ? StyleChangeReach.Document
            : Dependencies.PseudoClassChangeReach("target"),
        _ => StyleChangeReach.Unknown,
    };

    /// <summary>Whether any selector uses <c>:empty</c>.</summary>
    public bool UsesEmpty => Dependencies.UsesEmpty;

    /// <summary>The closest inclusive ancestor whose <c>:hover</c> state an attached selector
    /// can read, or null if none. Equal targets imply equal hover matches for unchanged rules and DOM.</summary>
    public Element? HoverStyleTarget(Element? pointerTarget)
        => pointerTarget is null ? null : Dependencies.HoverStyleTarget(pointerTarget);

    /// <summary>Resolver built from every <c>@counter-style</c> rule in the
    /// attached stylesheets (CSS Counter Styles 3 §3). Holds the predefined
    /// styles plus any author-defined ones. Use
    /// <see cref="CounterStyleResolver.Render(string, int)"/> to turn a counter
    /// integer into its marker text.</summary>
    public CounterStyleResolver CounterStyles => (_counterStyles ??= BuildCounterStyles()).Document;

    /// <summary>Resolves names in the tree that supplied the list marker
    /// or generated content, including references inherited by the style.</summary>
    public CounterStyleResolver CounterStylesFor(ComputedStyle style, PropertyId property)
    {
        ArgumentNullException.ThrowIfNull(style);
        return (_counterStyles ??= BuildCounterStyles()).Find(style.NameScopes?.For(property));
    }

    /// <summary>Custom properties registered via <c>@property</c> across the
    /// attached stylesheets (CSS Properties and Values API 1 §2) and by
    /// <see cref="ScriptRegistry"/>, keyed by name (including the leading
    /// <c>--</c>). Later <c>@property</c> rules of the same name win, matching
    /// the cascade's last-wins order, and a script registration wins over
    /// every rule. The cascade applies each registration's syntax, inheritance
    /// and initial value.</summary>
    public IReadOnlyDictionary<string, PropertiesValues.RegisteredProperty> RegisteredProperties
        => Registrations.Rules;

    /// <summary>The document's script registrations
    /// (<c>CSS.registerProperty</c>).</summary>
    public PropertiesValues.CustomPropertyRegistry ScriptRegistry => _scriptRegistry;

    private readonly PropertiesValues.CustomPropertyRegistry _scriptRegistry;

    private IReadOnlyDictionary<string, PropertiesValues.CustomPropertyRegistration> CustomPropertyRegistrations
        => Registrations.Cascade;

    private PropertyRegistrations Registrations
        => _registeredProperties is { } built && built.ScriptVersion == _scriptRegistry.Version
            ? built
            : _registeredProperties = BuildRegisteredProperties();

    // Built on first use after a sheet change: adding each sheet of a page
    // would otherwise parse every earlier sheet again. Concurrent cascades
    // may each build them; the results are equal.
    private ScopedCounterStyles? _counterStyles;
    private FontAlternates? _fontAlternates;
    private PropertyRegistrations? _registeredProperties;

    private sealed record PropertyRegistrations(
        IReadOnlyDictionary<string, PropertiesValues.RegisteredProperty> Rules,
        IReadOnlyDictionary<string, PropertiesValues.CustomPropertyRegistration> Cascade,
        int ScriptVersion);

    private readonly AnimationTimeline _timeline;

    /// <summary>
    /// Build a style engine. <paramref name="registry"/> is
    /// <see cref="PropertiesValues.CustomPropertyRegistry.For"/> of the
    /// document the engine styles, or a new registry for an engine with no
    /// document.
    /// </summary>
    public StyleEngine(
        PropertiesValues.CustomPropertyRegistry registry,
        bool includeUserAgentStyleSheet = true,
        ILoggerFactory? loggerFactory = null)
        : this(registry, includeUserAgentStyleSheet, loggerFactory, timeline: null)
    {
    }

    /// <summary>
    /// Build a style engine that draws its animation/transition state from
    /// <paramref name="timeline"/>. Pass a timeline the caller keeps alive across
    /// layout passes (one per document) so animation playback survives a
    /// relayout — the <see cref="StyleEngine"/> itself is rebuilt every layout,
    /// but the timeline is not. When <paramref name="timeline"/> is <c>null</c> a
    /// fresh, engine-local timeline is created (the single-shot render and unit
    /// test default).
    /// </summary>
    public StyleEngine(
        PropertiesValues.CustomPropertyRegistry registry,
        bool includeUserAgentStyleSheet,
        ILoggerFactory? loggerFactory,
        AnimationTimeline? timeline)
    {
        ArgumentNullException.ThrowIfNull(registry);
        _scriptRegistry = registry;
        _loggerFactory = loggerFactory ?? NullLoggerFactory.Instance;
        _log = _loggerFactory.CreateLogger<StyleEngine>();
        _timeline = timeline ?? new AnimationTimeline();
        _timeline.Compositor.Cascade = this;
        // The keyframe registry tracks the *current* stylesheet set, which is
        // re-attached on every layout. A reused timeline still holds the prior
        // layout's keyframes, so clear them before AddStyleSheet re-registers
        // from this layout's sheets. Playback state (active instances, script
        // animations, transition snapshots) lives elsewhere and is preserved.
        _timeline.Animations.ClearKeyframes();
        foreach (var origin in Enum.GetValues<StyleOrigin>())
        {
            _layerOrders[origin] = new LayerOrder();
        }

        if (includeUserAgentStyleSheet)
        {
            AddStyleSheet(s_userAgentSheet);
        }
    }

    /// <summary>The animation engine fed by <c>@keyframes</c> rules in every
    /// stylesheet attached via <see cref="AddStyleSheet(StyleSheet)"/>. Sample with
    /// <see cref="AnimationEngine.GetEffective(Element, AnimatedProperty, Func{CssValue, CssValue})"/> after
    /// cascaded declarations have been fed to it. Lives on the
    /// <see cref="AnimationTimeline"/> so it outlives this engine.</summary>
    public AnimationEngine AnimationEngine => _timeline.Animations;

    /// <summary>The transition engine. Independent from animations but exposed
    /// here so callers can route both through one
    /// <see cref="StyleEngine"/> instance.</summary>
    public TransitionEngine TransitionEngine => _timeline.Transitions;

    // One parsed sheet for every engine, so its rule index is built once and
    // engines built for the same document hold the same sheets.
    private static readonly StyleSheet s_userAgentSheet = UaStyleSheet.Parse();

    // The modal dialog UA declarations that stay applied while a closing
    // dialog is still rendered in the top layer during an overlay transition.
    private static readonly IReadOnlyList<CssDeclaration> s_dialogTopLayerDeclarations =
        new CssParser("overflow: auto; position: fixed; inset-block: 0; max-width: calc(100% - 6px - 2em); max-height: calc(100% - 6px - 2em)")
            .ParseDeclarationList();
    private static readonly StyleSheet s_quirksSheet = UaStyleSheet.ParseQuirks();
    private static readonly StyleSheet s_tableContextSheet = UaStyleSheet.ParseTableContext();
    private static readonly StyleSheet s_listOptionSheet = UaStyleSheet.ParseListOption();
    private static readonly StyleSheet s_baseOptionSheet = UaStyleSheet.ParseBaseOption();

    /// <summary>Parses and indexes the shared user-agent rules. A host can do this
    /// while the first document is downloading.</summary>
    public static void PrepareUserAgentStyleSheet(ILoggerFactory loggerFactory)
    {
        ArgumentNullException.ThrowIfNull(loggerFactory);
        IndexFor(s_userAgentSheet, loggerFactory);
        IndexFor(s_quirksSheet, loggerFactory);
        IndexFor(s_tableContextSheet, loggerFactory);
        IndexFor(s_listOptionSheet, loggerFactory);
        IndexFor(s_baseOptionSheet, loggerFactory);
    }

    /// <summary>The state of an engine that, with the document, the
    /// interaction state and the container sizes, decides every computed style:
    /// the sheet objects of each tree in order, the media context, the font
    /// metrics and the script's property registrations. A
    /// <see cref="CascadeCache"/> follows interaction state itself.</summary>
    public sealed class RuleInputs
    {
        internal RuleInputs(
            MediaContext media,
            IFontMetricsProvider fontMetrics,
            StyleSheet[] documentSheets,
            Dictionary<ShadowRoot, StyleSheet[]> shadowSheets,
            int registryVersion)
        {
            Media = media;
            FontMetrics = fontMetrics;
            DocumentSheets = documentSheets;
            ShadowSheets = shadowSheets;
            RegistryVersion = registryVersion;
        }

        internal int RegistryVersion { get; }

        internal MediaContext Media { get; }

        internal IFontMetricsProvider FontMetrics { get; }

        internal StyleSheet[] DocumentSheets { get; }

        internal Dictionary<ShadowRoot, StyleSheet[]> ShadowSheets { get; }
    }

    /// <summary>A copy of this engine's rule inputs, which later changes to the
    /// engine do not reach.</summary>
    public RuleInputs CaptureRuleInputs()
    {
        var shadowSheets = new Dictionary<ShadowRoot, StyleSheet[]>(_shadowScopes.Count, ReferenceEqualityComparer.Instance);
        foreach (var (root, scope) in _shadowScopes)
        {
            shadowSheets.Add(root, [.. scope.Sheets]);
        }

        return new RuleInputs(_mediaContext, FontMetrics, [.. _documentSheets], shadowSheets, _scriptRegistry.Version);
    }

    /// <summary>Whether this engine computes, for every element of an unchanged
    /// document, the style an engine with <paramref name="inputs"/> computed.
    /// Container sizes and interaction state are not compared.</summary>
    public bool HasRuleInputs(RuleInputs inputs)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        if (_mediaContext != inputs.Media
            || _scriptRegistry.Version != inputs.RegistryVersion
            || !SameFontMetrics(FontMetrics, inputs.FontMetrics)
            || !_documentSheets.SequenceEqual(inputs.DocumentSheets, ReferenceEqualityComparer.Instance)
            || _shadowScopes.Count != inputs.ShadowSheets.Count)
        {
            return false;
        }

        foreach (var (root, scope) in _shadowScopes)
        {
            if (!inputs.ShadowSheets.TryGetValue(root, out var sheets)
                || !scope.Sheets.SequenceEqual(sheets, ReferenceEqualityComparer.Instance))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Whether this engine computes the styles of a new engine with
    /// the user-agent sheet, <paramref name="media"/>,
    /// <paramref name="fontMetrics"/>, <paramref name="documentSheets"/> in
    /// order, and each sheet of <paramref name="shadowSheets"/> added to its
    /// shadow root in order.</summary>
    public bool HasSheets(
        MediaContext media,
        IFontMetricsProvider fontMetrics,
        IReadOnlyList<StyleSheet> documentSheets,
        IReadOnlyList<(StyleSheet Sheet, ShadowRoot Scope)> shadowSheets)
    {
        ArgumentNullException.ThrowIfNull(media);
        ArgumentNullException.ThrowIfNull(fontMetrics);
        ArgumentNullException.ThrowIfNull(documentSheets);
        ArgumentNullException.ThrowIfNull(shadowSheets);
        if (_mediaContext != media
            || !SameFontMetrics(FontMetrics, fontMetrics)
            || _documentSheets.Count != documentSheets.Count + 1
            || !ReferenceEquals(_documentSheets[0], s_userAgentSheet)
            || !_documentSheets.Skip(1).SequenceEqual(documentSheets, ReferenceEqualityComparer.Instance))
        {
            return false;
        }

        var scopes = new Dictionary<ShadowRoot, List<StyleSheet>>(ReferenceEqualityComparer.Instance);
        foreach (var (sheet, scope) in shadowSheets)
        {
            if (!scopes.TryGetValue(scope, out var sheets))
            {
                sheets = [];
                scopes.Add(scope, sheets);
            }

            sheets.Add(sheet);
        }

        if (scopes.Count != _shadowScopes.Count)
        {
            return false;
        }

        foreach (var (root, sheets) in scopes)
        {
            if (!_shadowScopes.TryGetValue(root, out var scope)
                || !scope.Sheets.SequenceEqual(sheets, ReferenceEqualityComparer.Instance))
            {
                return false;
            }
        }

        return true;
    }

    private static bool SameFontMetrics(IFontMetricsProvider a, IFontMetricsProvider b)
        => ReferenceEquals(a, b) || (a is HeuristicFontMetricsProvider && b is HeuristicFontMetricsProvider);

    /// <summary>
    /// Elements whose subtrees hold each element of <paramref name="document"/>
    /// that this engine can style differently from an engine with
    /// <paramref name="inputs"/>, for the same document and interaction state.
    /// Null when the difference can reach other elements: other media, font
    /// metrics or property registrations, a reordered sheet, or a changed sheet with a rule other
    /// than a style rule, <c>@media</c> or <c>@supports</c>, or with a
    /// <c>::part()</c> or <c>::slotted()</c> selector.
    /// </summary>
    public List<Element>? RuleInputChangeRoots(RuleInputs inputs, Document document)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        ArgumentNullException.ThrowIfNull(document);
        if (_mediaContext != inputs.Media
            || _scriptRegistry.Version != inputs.RegistryVersion
            || !SameFontMetrics(FontMetrics, inputs.FontMetrics))
        {
            return null;
        }

        var previous = inputs.DocumentSheets;
        var kept = _documentSheets.Where(sheet => previous.Contains(sheet, ReferenceEqualityComparer.Instance)).ToList();
        if (!kept.SequenceEqual(previous.Where(sheet => kept.Contains(sheet, ReferenceEqualityComparer.Instance)), ReferenceEqualityComparer.Instance))
        {
            return null;
        }

        // A changed sheet restyles only the elements its selectors match,
        // and they match as the last compound of a selector does.
        var subjects = new List<CompoundSelector>();
        var layersHold = HasLayerOrderOf(previous);
        foreach (var sheet in _documentSheets.Concat(previous))
        {
            if (!kept.Contains(sheet, ReferenceEqualityComparer.Instance) && !AddSubjects(sheet, subjects, layersHold))
            {
                return null;
            }
        }

        var roots = new List<Element>();
        if (subjects.Count > 0)
        {
            foreach (var node in document.Descendants())
            {
                if (node is Element element && SelectorDependencies.MayMatchAnyStatic(element, subjects))
                {
                    roots.Add(element);
                }
            }
        }

        // A shadow tree's sheets style only its host and the host's flat tree.
        foreach (var root in _shadowScopes.Keys.Concat(inputs.ShadowSheets.Keys).Distinct(ReferenceEqualityComparer.Instance).Cast<ShadowRoot>())
        {
            StyleSheet[] now = _shadowScopes.TryGetValue(root, out var scope) ? [.. scope.Sheets] : [];
            var before = inputs.ShadowSheets.GetValueOrDefault(root) ?? [];
            if (now.SequenceEqual(before, ReferenceEqualityComparer.Instance))
            {
                continue;
            }

            foreach (var sheet in now.Concat(before))
            {
                if (!AddSubjects(sheet, [], layersHold: false))
                {
                    return null;
                }
            }

            if (root.Host.IsConnected)
            {
                roots.Add(root.Host);
            }
        }

        return roots;
    }

    // CSS Cascade 5 §6.4: the document's layer order follows the order in which its sheets name their layers.
    private bool HasLayerOrderOf(IReadOnlyList<StyleSheet> sheets)
    {
        var orders = new Dictionary<StyleOrigin, LayerOrder>();
        foreach (var sheet in sheets)
        {
            if (!s_sheetIndexes.TryGetValue(sheet, out var index))
            {
                return false;
            }

            if (index.LayerPaths.Count > 0)
            {
                if (!orders.TryGetValue(sheet.Origin, out var order))
                {
                    order = new LayerOrder();
                    orders.Add(sheet.Origin, order);
                }

                RegisterLayers(index, order);
            }
        }

        foreach (var (origin, now) in _layerOrders)
        {
            IReadOnlyDictionary<string, int> before = orders.TryGetValue(origin, out var order) ? order.AllLayers : new Dictionary<string, int>();
            if (before.Count != now.AllLayers.Count)
            {
                return false;
            }

            foreach (var (path, index) in now.AllLayers)
            {
                if (!before.TryGetValue(path, out var was) || was != index)
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static bool AddSubjects(StyleSheet sheet, List<CompoundSelector> subjects, bool layersHold)
    {
        if (!HasOnlyStyleRules(sheet.Rules, layersHold) || !s_sheetIndexes.TryGetValue(sheet, out var index))
        {
            return false;
        }

        foreach (var list in index.SelectorLists)
        {
            foreach (var complex in list.Selectors)
            {
                foreach (var part in complex.Parts)
                {
                    if (part.Compound.SimpleSelectors.Any(simple => simple is PartSelector or SlottedSelector))
                    {
                        return false;
                    }
                }

                subjects.Add(complex.Parts[^1].Compound);
            }
        }

        return true;
    }

    // With the layer order unchanged, a layer statement changes nothing and a layer block holds style rules.
    private static bool HasOnlyStyleRules(IReadOnlyList<CssRule> rules, bool layersHold)
    {
        foreach (var rule in rules)
        {
            var allowed = rule switch
            {
                StyleRule style => HasOnlyStyleRules(style.NestedRulesOrEmpty, layersHold),
                AtRule { Name: var name } at when name.Equals("media", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("supports", StringComparison.OrdinalIgnoreCase)
                    || (layersHold && name.Equals("layer", StringComparison.OrdinalIgnoreCase)) => HasOnlyStyleRules(at.Rules, layersHold),
                _ => false,
            };
            if (!allowed)
            {
                return false;
            }
        }

        return true;
    }

    public MediaContext MediaContext
    {
        get => _mediaContext;
        set
        {
            value ??= MediaContext.Default;
            // Hosts set the context before every layout. An equal context
            // keeps the cached @media results.
            if (value != _mediaContext)
            {
                _mediaContext = value;
                _mediaMatches = new(ReferenceEqualityComparer.Instance);
                _counterStyles = null;
                _fontAlternates = null;
                _registeredProperties = null;
                _functions = null;
                _positionRules = null;
                if (_hasMediaLayers)
                {
                    RebuildLayers();
                }
                if (_hasMediaKeyframes || _hasMediaLayers)
                {
                    RebuildKeyframes();
                }
            }
        }
    }

    /// <summary>Provider that resolves real font glyph metrics (x-height, cap-height,
    /// '0' advance, ideographic advance) for the cascaded font. Defaults to a
    /// heuristic implementation that derives metrics from <c>font-size</c>. A
    /// real shaping-aware backend should replace this.</summary>
    public IFontMetricsProvider FontMetrics { get; set; } = new HeuristicFontMetricsProvider();

    /// <summary>Whether matching a style rule can require a measured query container.</summary>
    public bool HasSizeQueries { get; private set; }
    public bool HasScrollQueries { get; private set; }

    /// <summary>Whether style declarations can request a last remembered size.</summary>
    public bool HasIntrinsicSizeObservation { get; private set; }

    /// <summary>Each size query container, used for <c>cq*</c> units and
    /// <c>@container</c> size queries. Returns null for an element that is not a
    /// size container. Container units resolve each axis independently. A size
    /// query requires one ancestor that answers every axis in its condition.
    /// Layout sets this after it lays the containers out.</summary>
    public Func<Element, QueryContainer?>? ContainerSizeLookup { get; set; }

    /// <summary>When set, receives each computed style that read a query container
    /// size through a <c>cq*</c> unit or an <c>@container</c> query, with the element
    /// it was computed for and the container sizes it read. Pseudo-element styles
    /// record their originating element.</summary>
    public System.Collections.Concurrent.ConcurrentDictionary<ComputedStyle, (Element Element, IReadOnlyList<ContainerRead> Reads)>? ContainerSizeReads { get; set; }

    /// <summary>The query container size <paramref name="element"/> resolves
    /// <c>cq*</c> units against when <paramref name="name"/> is null, else
    /// the first container of that name,
    /// under the current <see cref="ContainerSizeLookup"/>. An axis is null when
    /// no container answers it.</summary>
    public (double? Width, double? Height) ContainerSizeFor(Element element, string? name) => FindContainerSize(element, name);

    /// <summary>Whether a size or axis used by a computed style changed after layout.</summary>
    public bool ContainerReadChanged(Element element, ContainerRead read, CascadeCache cache) => read.Query is { } query
        ? ReadQueryContainer(element, read.ForPseudoElement, query, matching: null, cache).Read != read
        : FindContainerSize(element, read.Name) != (read.Width, read.Height);

    // The container sizes the cascade on this thread read since the last style
    // it finished, for ContainerSizeReads.
    [ThreadStatic]
    private static (Element Element, List<ContainerRead> Reads)? t_containerRead;

    /// <summary>Adds a sheet with no scope root. A user agent or user sheet
    /// applies in every tree. An author sheet applies to the elements that are
    /// not in a shadow tree.</summary>
    public void AddStyleSheet(StyleSheet sheet)
    {
        ArgumentNullException.ThrowIfNull(sheet);
        _documentSheets.Add(sheet);
        Register(sheet, _layerOrders[sheet.Origin]);
    }

    /// <summary>Adds an author sheet whose tree context is the shadow tree of
    /// <paramref name="scope"/> (CSS Shadow 1 §3.2.1). Its selectors match the
    /// elements of that tree, and <c>:host</c> matches the tree's host.</summary>
    public void AddStyleSheet(StyleSheet sheet, ShadowRoot scope)
    {
        ArgumentNullException.ThrowIfNull(sheet);
        ArgumentNullException.ThrowIfNull(scope);
        if (sheet.Origin != StyleOrigin.Author)
        {
            throw new ArgumentException("Only an author sheet can belong to a shadow tree.", nameof(sheet));
        }

        if (!_shadowScopes.TryGetValue(scope, out var shadowScope))
        {
            shadowScope = new ShadowScope();
            _shadowScopes.Add(scope, shadowScope);
        }

        shadowScope.Sheets.Add(sheet);
        Register(sheet, shadowScope.Layers, scope);
    }

    private void Register(StyleSheet sheet, LayerOrder layerOrder, ShadowRoot? scope = null)
    {
        _sheets.Add((sheet, layerOrder, scope));
        var index = IndexFor(sheet, _loggerFactory);
        RegisterLayers(index, layerOrder);

        _sheetIndexes[sheet] = index;
        _dependencies = null;
        IncludeSheetFlags(index);
        _referencedAttributes.UnionWith(index.ReferencedAttributes);
        if (index.Keyframes.Count > 0)
        {
            RebuildKeyframes();
        }
        _counterStyles = null;
        _fontAlternates = null;
        _registeredProperties = null;
        _functions = null;
        _positionRules = null;
    }

    private void IncludeSheetFlags(SheetIndex index)
    {
        _structuralRebuildSensitive |= index.UsesHasOrEmpty;
        _hasStyleQueries |= index.HasStyleQueries;
        HasSizeQueries |= index.HasSizeQueries;
        HasScrollQueries |= index.HasScrollQueries;
        HasIntrinsicSizeObservation |= index.HasIntrinsicSizeObservation;
        HasPositionFallbacks |= index.HasPositionFallbacks;
        _usesAttr |= index.UsesAttr;
        _hasMediaKeyframes |= index.HasMediaKeyframes;
        _hasMediaLayers |= index.HasMediaLayers;
    }

    private void ClearSheetFlags()
    {
        _structuralRebuildSensitive = false;
        _hasStyleQueries = false;
        HasSizeQueries = false;
        HasScrollQueries = false;
        HasIntrinsicSizeObservation = false;
        HasPositionFallbacks = false;
        _usesAttr = false;
        _hasMediaKeyframes = false;
        _hasMediaLayers = false;
    }

    private void RegisterLayers(SheetIndex index, LayerOrder order)
    {
        // CSS Cascade 5 §6.4.3: element-sensitive conditions always contribute.
        foreach (var (path, conditions) in index.LayerPaths)
        {
            if (ConditionsMatch(conditions, element: null))
            {
                order.RegisterLayer(path);
            }
        }
    }

    private void RebuildLayers()
    {
        foreach (var layers in _layerOrders.Values)
        {
            layers.Clear();
        }

        foreach (var scope in _shadowScopes.Values)
        {
            scope.Layers.Clear();
        }

        foreach (var (sheet, layers, _) in _sheets)
        {
            RegisterLayers(_sheetIndexes[sheet], layers);
        }
    }

    public void RemoveStyleSheet(StyleSheet sheet)
    {
        ArgumentNullException.ThrowIfNull(sheet);
        _sheets.RemoveAll(entry => ReferenceEquals(entry.Sheet, sheet));
        _documentSheets.RemoveAll(existing => ReferenceEquals(existing, sheet));
        foreach (var shadowScope in _shadowScopes.Values)
        {
            shadowScope.Sheets.RemoveAll(existing => ReferenceEquals(existing, sheet));
        }

        if (_sheetIndexes.Remove(sheet, out var index) && index.LayerPaths.Count > 0)
        {
            RebuildLayers();
        }
        _dependencies = null;
        ClearSheetFlags();
        foreach (var remaining in _sheetIndexes.Values)
        {
            IncludeSheetFlags(remaining);
        }
        RebuildKeyframes();
        _counterStyles = null;
        _fontAlternates = null;
        _registeredProperties = null;
        _functions = null;
        _positionRules = null;
    }

    /// <summary>Removes the author sheets of the document tree and of every
    /// shadow tree, and keeps the user-agent and user sheets. A host calls this
    /// before it adds the current author sheets again after a CSSOM edit.</summary>
    public void ClearAuthorStyleSheets()
    {
        var kept = _documentSheets.Where(s => s.Origin != StyleOrigin.Author).ToList();
        _sheets.Clear();
        _documentSheets.Clear();
        _shadowScopes.Clear();
        _sheetIndexes.Clear();
        _dependencies = null;
        ClearSheetFlags();
        foreach (var origin in Enum.GetValues<StyleOrigin>())
        {
            _layerOrders[origin] = new LayerOrder();
        }

        AnimationEngine.ClearKeyframes();
        foreach (var sheet in kept)
        {
            AddStyleSheet(sheet);
        }

        _counterStyles = null;
        _fontAlternates = null;
        _registeredProperties = null;
        _functions = null;
        _positionRules = null;
    }

    private ScopedCounterStyles BuildCounterStyles()
        => new(TreeDefinitions(static index => index.CounterStyles));

    private PropertyRegistrations BuildRegisteredProperties()
    {
        var map = new Dictionary<string, PropertiesValues.RegisteredProperty>();
        foreach (var registered in ActiveDefinitions(static index => index.RegisteredProperties))
        {
            map[registered.Name] = registered;
        }

        // §3.1: a script registration hides any @property rule of its name.
        var script = _scriptRegistry;
        foreach (var (name, registered) in script.Registered)
        {
            map[name] = registered;
        }

        var cascade = new Dictionary<string, PropertiesValues.CustomPropertyRegistration>(map.Count, StringComparer.Ordinal);
        foreach (var (name, registered) in map)
        {
            // The parser and the script registry keep only valid registrations.
            cascade[name] = PropertiesValues.CustomPropertyRegistration.TryCreate(registered)!;
        }

        return new PropertyRegistrations(map, cascade, script.Version);
    }

    private void RebuildKeyframes()
    {
        AnimationEngine.ClearKeyframes();
        foreach (var (keyframes, scope) in TreeDefinitions(static index => index.Keyframes))
        {
            AnimationEngine.RegisterKeyframes(keyframes, scope);
        }
    }

    // A global definition uses origin, layer, and source order. Enclosing
    // @media and @supports rules apply, while element conditions do not.
    private IEnumerable<T> ActiveDefinitions<T>(Func<SheetIndex, List<NameDefinition<T>>> definitions)
        => TreeDefinitions(definitions).Select(static entry => entry.Value);

    private IEnumerable<(T Value, ShadowRoot? Scope)> TreeDefinitions<T>(Func<SheetIndex, List<NameDefinition<T>>> definitions)
    {
        var active = from entry in _sheets
                     from definition in definitions(_sheetIndexes[entry.Sheet])
                     where ConditionsMatch(definition.Conditions, element: null)
                     orderby entry.Sheet.Origin, new DefinitionLayer(definition.LayerPath, entry.Layers.GetIndex(definition.LayerPath))
                     select (definition.Value, entry.Scope);
        return active;
    }

    private readonly record struct DefinitionLayer(string? Path, int Index) : IComparable<DefinitionLayer>
    {
        public int CompareTo(DefinitionLayer other) => LayerOrder.Compare(Path, Index, other.Path, other.Index);
    }

    private sealed record NameDefinition<T>(T Value, string? LayerPath, IReadOnlyList<RuleCondition> Conditions);

    /// <summary>True if any selector in <paramref name="index"/> uses
    /// <c>:has()</c> or <c>:empty</c> (recursing into <c>:is()</c>/<c>:where()</c>/
    /// <c>:not()</c>/<c>:has()</c> arguments). Those make an element's match
    /// depend on its descendants/emptiness, so a structural change can restyle
    /// outside the changed parent's subtree.</summary>
    private static bool SheetUsesHasOrEmpty(SheetIndex index)
    {
        foreach (var parsed in index.SelectorLists)
        {
            if (SelectorListUsesHasOrEmpty(parsed))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Collect every attribute name referenced by an attribute selector
    /// in <paramref name="index"/> (recursing into functional pseudo arguments)
    /// into <paramref name="sink"/>. Selector-aware invalidation (plan §7).</summary>
    private static void CollectReferencedAttributes(SheetIndex index, HashSet<string> sink)
    {
        foreach (var parsed in index.SelectorLists)
        {
            CollectReferencedAttributes(parsed, sink);
        }
    }

    private static void CollectReferencedAttributes(SelectorList list, HashSet<string> sink)
    {
        foreach (var complex in list.Selectors)
        {
            foreach (var part in complex.Parts)
            {
                foreach (var simple in part.Compound.SimpleSelectors)
                {
                    if (simple is AttributeSelector attr)
                    {
                        sink.Add(attr.Name);
                    }
                    else if (simple is PartSelector)
                    {
                        sink.Add("part");
                        sink.Add("exportparts");
                    }
                    else if (simple is SlottedSelector slotted)
                    {
                        CollectReferencedAttributes(new SelectorList([new ComplexSelector([new(slotted.Argument, SelectorCombinator.None)])]), sink);
                    }
                    else if (simple is PseudoClassSelector pc)
                    {
                        switch (pc.Argument)
                        {
                            case SelectorList nested: CollectReferencedAttributes(nested, sink); break;
                            case NthArgument { OfSelector: { } of }: CollectReferencedAttributes(of, sink); break;
                        }
                    }
                }
            }
        }
    }

    private static void CollectAttrFunctionNames(IReadOnlyList<CssRule> rules, HashSet<string> sink)
    {
        foreach (var rule in rules)
        {
            switch (rule)
            {
                case StyleRule styleRule:
                    CollectAttrFunctionNames(styleRule.Declarations, sink);
                    CollectAttrFunctionNames(styleRule.NestedRulesOrEmpty, sink);
                    break;
                case AtRule atRule:
                    CollectAttrFunctionNames(atRule.Declarations, sink);
                    CollectAttrFunctionNames(atRule.Rules, sink);
                    break;
            }
        }
    }

    private static void CollectAttrFunctionNames(IReadOnlyList<CssDeclaration> declarations, HashSet<string> sink)
    {
        foreach (var declaration in declarations)
        {
            CollectAttrFunctionNames(declaration.Value, sink);
        }
    }

    // Works on raw component values so it also sees attr() inside a custom property or a
    // var()-bearing shorthand, which are not parsed into values until they are substituted.
    private static void CollectAttrFunctionNames(IReadOnlyList<CssComponentValue> values, HashSet<string> sink)
    {
        foreach (var value in values)
        {
            switch (value)
            {
                case CssFunction function:
                    if (function.Name.Equals("attr", StringComparison.OrdinalIgnoreCase))
                    {
                        var position = 0;
                        var head = new ComponentValues(function.Values).ReadArgument(ref position);
                        if (CssAttrArgument.TryParse(CssAttrArgument.Unwrap(head), out var attribute))
                        {
                            sink.Add(attribute.Name);
                        }
                    }

                    CollectAttrFunctionNames(function.Values, sink);
                    break;
                case CssSimpleBlock block:
                    CollectAttrFunctionNames(block.Values, sink);
                    break;
            }
        }
    }

    private static bool SelectorListUsesHasOrEmpty(SelectorList list)
    {
        foreach (var complex in list.Selectors)
        {
            foreach (var part in complex.Parts)
            {
                foreach (var simple in part.Compound.SimpleSelectors)
                {
                    if (simple is not PseudoClassSelector pc)
                    {
                        continue;
                    }

                    if (pc.Name is "has" or "empty")
                    {
                        return true;
                    }
                    // Recurse into functional pseudo arguments (:is/:where/:not/:has).
                    switch (pc.Argument)
                    {
                        case SelectorList nested when SelectorListUsesHasOrEmpty(nested):
                            return true;
                        case NthArgument { OfSelector: { } of } when SelectorListUsesHasOrEmpty(of):
                            return true;
                    }
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Per-sheet cascade plan. Style rules are flattened through
    /// <c>@media</c>/<c>@supports</c>/<c>@container</c>/<c>@layer</c> and CSS
    /// nesting, then bucketed by the rightmost simple selector so per-element
    /// cascade starts from candidates instead of walking every rule. Built once
    /// per sheet object and shared by every engine that adds the sheet: a CSSOM
    /// edit replaces the sheet object.
    /// </summary>
    private sealed class SheetIndex
    {
        public SelectorIndex<IndexedStyleRule> Selectors { get; } = new();

        // A selector's sequence is its position in the index, even when it
        // shares buckets or a declaration block with other selectors.
        private readonly List<Specificity> _specificities = [];

        public void AddSelectors(SelectorList list, IndexedStyleRule rule)
        {
            var selectors = list.Selectors;
            for (var i = 0; i < selectors.Count; i++)
            {
                var selector = selectors[i];
                Selectors.Add(selector, rule);
                _specificities.Add(selector.Specificity);
            }
        }

        public Specificity SpecificityOf(SelectorIndexEntry<IndexedStyleRule> entry) => _specificities[entry.Sequence];

        /// <summary>The entries of <see cref="Selectors"/> whose rule declares
        /// <c>content</c>, which decides whether a pseudo-element generates a box.</summary>
        public SelectorIndex<IndexedStyleRule> ContentSelectors { get; } = new();

        public List<SelectorList> SelectorLists { get; } = [];

        public List<(string Path, IReadOnlyList<RuleCondition> Conditions)> LayerPaths { get; } = [];
        public bool HasMediaLayers { get; set; }
        public List<NameDefinition<KeyframesRule>> Keyframes { get; } = [];
        public List<NameDefinition<CounterStyleRule>> CounterStyles { get; } = [];
        public List<NameDefinition<FontFeatureValues>> FontFeatures { get; } = [];
        public List<NameDefinition<PropertiesValues.RegisteredProperty>> RegisteredProperties { get; } = [];
        public List<NameDefinition<CustomFunction>> Functions { get; } = [];
        public List<NameDefinition<PositionDefinition>> PositionRules { get; } = [];
        public bool HasMediaKeyframes { get; set; }
        public bool HasStyleQueries { get; set; }
        public bool HasSizeQueries { get; set; }
        public bool HasScrollQueries { get; set; }
        public bool HasIntrinsicSizeObservation { get; set; }
        public bool HasPositionFallbacks { get; set; }

        public bool UsesHasOrEmpty { get; set; }

        public IReadOnlyCollection<string> ReferencedAttributes { get; set; } = [];

        public SelectorDependencies Dependencies { get; } = new();

        /// <summary>A declaration of the sheet calls <c>attr()</c>.</summary>
        public bool UsesAttr { get; set; }

        /// <summary>The sheet's <see cref="StyleSheet.OwnerNode"/>.</summary>
        public required Element? Owner { get; init; }
    }

    private static readonly ConditionalWeakTable<StyleSheet, SheetIndex> s_sheetIndexes = new();

    /// <summary>The author sheets whose tree context is one shadow tree.
    /// Cascade layers are ordered within a context (CSS Cascade 5 §6.4).</summary>
    private sealed class ShadowScope
    {
        public List<StyleSheet> Sheets { get; } = [];

        public LayerOrder Layers { get; } = new();
    }

    private sealed class IndexedStyleRule(
        StyleRule rule,
        IReadOnlyList<RuleCondition> conditions,
        int sourceOrder,
        string? layerPath,
        ScopeCondition? scope)
    {
        public StyleRule Rule { get; } = rule;
        public IReadOnlyList<RuleCondition> Conditions { get; } = conditions;
        public int SourceOrder { get; } = sourceOrder;
        public string? LayerPath { get; } = layerPath;

        /// <summary>The innermost <c>@scope</c> around the rule, or null.</summary>
        public ScopeCondition? Scope { get; } = scope;

        /// <summary>Whether a declaration calls attr(), whose value comes from
        /// the element rather than the rule.</summary>
        public bool ReadsAttributes { get; } = rule.Declarations.Any(static d => UsesAttr(d.Value));
    }

    private static SheetIndex IndexFor(StyleSheet sheet, ILoggerFactory loggerFactory) =>
        s_sheetIndexes.GetOrAdd(sheet, BuildSheetIndex, loggerFactory);

    private static SheetIndex BuildSheetIndex(StyleSheet sheet, ILoggerFactory loggerFactory)
    {
        var index = new SheetIndex { Owner = sheet.OwnerNode };
        var sourceOrder = 0;
        var log = loggerFactory.CreateLogger(typeof(StyleEngine));
        IndexRules(
            index,
            Cssom.CssomImportRule.RulesForCascade(sheet),
            log,
            currentLayerPath: null,
            SelectorParseContext.ForRules(sheet.Rules),
            conditions: sheet.Media is { } media ? [SheetMediaCondition(media)] : [],
            scope: null,
            ref sourceOrder);
        index.UsesHasOrEmpty = SheetUsesHasOrEmpty(index);
        var attributes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        CollectReferencedAttributes(index, attributes);
        CollectAttrFunctionNames(sheet.Rules, attributes);
        index.ReferencedAttributes = attributes;
        index.UsesAttr = UsesAttr(sheet.Rules);
        return index;
    }

    // Retain the sheet's URL through nested rules and imported sheets.
    internal static IReadOnlyList<CssRule> WithBaseUrl(IReadOnlyList<CssRule> rules, Starling.Url.Url baseUrl)
    {
        CssRule[]? rewritten = null;
        for (var i = 0; i < rules.Count; i++)
        {
            var rule = rules[i];
            var updated = rule switch
            {
                StyleRule style => WithBaseUrl(style, baseUrl),
                AtRule { Name: "counter-style" } counter when WithBaseUrl(counter.Declarations, baseUrl) is { } descriptors
                    => counter with { Declarations = descriptors },
                AtRule { Rules.Count: > 0 } at when WithBaseUrl(at.Rules, baseUrl) is var nested && !ReferenceEquals(nested, at.Rules)
                    => at with { Rules = nested },
                _ => rule,
            };
            if (!ReferenceEquals(updated, rule))
            {
                rewritten ??= [.. rules];
                rewritten[i] = updated;
            }
        }

        return rewritten ?? rules;
    }

    private static CssDeclaration[]? WithBaseUrl(IReadOnlyList<CssDeclaration> source, Starling.Url.Url baseUrl)
    {
        CssDeclaration[]? declarations = null;
        for (var i = 0; i < source.Count; i++)
        {
            var declaration = source[i];
            var updated = ComputedUrls.WithBase(declaration, baseUrl);
            if (!ReferenceEquals(declaration, updated))
            {
                declarations ??= [.. source];
                declarations[i] = updated;
            }
        }
        return declarations;
    }

    private static StyleRule WithBaseUrl(StyleRule rule, Starling.Url.Url baseUrl)
    {
        var declarations = WithBaseUrl(rule.Declarations, baseUrl);
        var nested = rule.NestedRulesOrEmpty.Count > 0 ? WithBaseUrl(rule.NestedRulesOrEmpty, baseUrl) : rule.NestedRules;
        return declarations is null && ReferenceEquals(nested, rule.NestedRules)
            ? rule
            : rule with { Declarations = (IReadOnlyList<CssDeclaration>?)declarations ?? rule.Declarations, NestedRules = nested };
    }

    // Text that does not parse as one media rule prelude, such as one with
    // a brace, matches nothing.
    private static RuleCondition SheetMediaCondition(string media)
        => new(RuleConditionKind.Media, ParseMediaRule(media) ?? ParseMediaRule("not all")!);

    private static AtRule? ParseMediaRule(string media)
        => CssParser.ParseStyleSheet($"@media {media} {{}}").Rules is [AtRule { Name: "media" } rule] ? rule : null;

    private static bool UsesAttr(IReadOnlyList<CssRule> rules)
    {
        foreach (var rule in rules)
        {
            var uses = rule switch
            {
                StyleRule style => style.Declarations.Any(d => UsesAttr(d.Value)) || UsesAttr(style.NestedRulesOrEmpty),
                AtRule at => at.Declarations.Any(d => UsesAttr(d.Value)) || UsesAttr(at.Rules)
                    || at.Name.Equals("function", StringComparison.OrdinalIgnoreCase) && UsesAttr(at.Prelude),
                _ => false,
            };
            if (uses)
            {
                return true;
            }
        }

        return false;
    }

    private static bool UsesAttr(IReadOnlyList<CssComponentValue> values)
    {
        foreach (var value in values)
        {
            var uses = value switch
            {
                CssFunction function => function.Name.Equals("attr", StringComparison.OrdinalIgnoreCase) || UsesAttr(function.Values),
                CssSimpleBlock block => UsesAttr(block.Values),
                _ => false,
            };
            if (uses)
            {
                return true;
            }
        }

        return false;
    }

    private static void IndexRules(
        SheetIndex index,
        IReadOnlyList<CssRule> rules,
        ILogger log,
        string? currentLayerPath,
        SelectorParseContext selectors,
        IReadOnlyList<RuleCondition> conditions,
        ScopeCondition? scope,
        ref int sourceOrder)
    {
        foreach (var rule in rules)
        {
            switch (rule)
            {
                case StyleRule styleRule:
                    // CSS Syntax 3 §5: an invalid selector causes the rule to be dropped, but
                    // other rules in the stylesheet must still apply. Swallow per-rule parse
                    // failures instead of aborting the whole indexing pass.
                    SelectorList parsed;
                    try
                    {
                        // Nested declarations retain the parent rule's exact
                        // subjects, including pseudo-elements (CSS Nesting 1 §5).
                        parsed = selectors.Nesting switch
                        {
                            PseudoClassSelector { Name: "is", Argument: SelectorList parent }
                                when styleRule.IsNestedDeclarations => parent,
                            { } nesting => SelectorParser.ParseRelativeSelectorList(styleRule.Prelude, selectors, nesting),
                            null => SelectorParser.ParseSelectorList(styleRule.Prelude, selectors),
                        };
                    }
                    catch (FormatException ex)
                    {
                        StyleEngineLog.InvalidSelector(log, ex.Message);
                        break;
                    }
                    index.SelectorLists.Add(parsed);
                    index.Dependencies.AddRule(parsed);
                    if (styleRule.Declarations.Count > 0)
                    {
                        var indexedRule = new IndexedStyleRule(
                            ArbitrarySubstitution.WithAttributeNamespaces(styleRule, selectors.Namespaces),
                            conditions,
                            sourceOrder++,
                            currentLayerPath,
                            scope);
                        index.AddSelectors(parsed, indexedRule);
                        if (!index.HasPositionFallbacks)
                        {
                            index.HasPositionFallbacks = styleRule.Declarations.Any(static d =>
                                d.Name.Equals("position-try", StringComparison.OrdinalIgnoreCase)
                                || d.Name.Equals("position-try-fallbacks", StringComparison.OrdinalIgnoreCase));
                        }
                        if (!index.HasIntrinsicSizeObservation)
                        {
                            foreach (var declaration in styleRule.Declarations)
                            {
                                if (declaration.Name.StartsWith("contain-intrinsic-", StringComparison.OrdinalIgnoreCase)
                                    || declaration.Name.Equals("content-visibility", StringComparison.OrdinalIgnoreCase))
                                {
                                    index.HasIntrinsicSizeObservation = true;
                                    break;
                                }
                            }
                        }
                        if (RuleDeclaresContent(styleRule))
                        {
                            index.ContentSelectors.Add(parsed, indexedRule);
                        }
                    }
                    if (styleRule.NestedRulesOrEmpty.Count > 0)
                    {
                        IndexRules(
                            index,
                            styleRule.NestedRulesOrEmpty,
                            log,
                            currentLayerPath,
                            selectors with { Nesting = new PseudoClassSelector("is", parsed), ScopeAnchors = false },
                            conditions,
                            scope,
                            ref sourceOrder);
                    }
                    break;
                case AtRule atRule when atRule.Name.Equals("media", StringComparison.OrdinalIgnoreCase):
                    IndexRules(
                        index,
                        atRule.Rules,
                        log,
                        currentLayerPath,
                        selectors.InGroup(atRule),
                        AppendCondition(conditions, new RuleCondition(RuleConditionKind.Media, atRule)),
                        scope,
                        ref sourceOrder);
                    break;
                case AtRule atRule when atRule.Name.Equals("supports", StringComparison.OrdinalIgnoreCase):
                    IndexRules(
                        index,
                        atRule.Rules,
                        log,
                        currentLayerPath,
                        selectors.InGroup(atRule),
                        AppendCondition(conditions, new RuleCondition(RuleConditionKind.Supports, atRule, selectors)),
                        scope,
                        ref sourceOrder);
                    break;
                case AtRule atRule when atRule.Name.Equals("container", StringComparison.OrdinalIgnoreCase):
                    var condition = new RuleCondition(RuleConditionKind.Container, atRule);
                    index.HasStyleQueries |= condition.ContainerQueries.Any(static query => query.QueriesStyle);
                    index.HasSizeQueries |= condition.ContainerQueries.Any(static query => query.QueriesSize);
                    index.HasScrollQueries |= condition.ContainerQueries.Any(static query => query.QueriesScroll);
                    IndexRules(
                        index,
                        atRule.Rules,
                        log,
                        currentLayerPath,
                        selectors,
                        AppendCondition(conditions, condition),
                        scope,
                        ref sourceOrder);
                    break;
                case AtRule atRule when atRule.Name.Equals("layer", StringComparison.OrdinalIgnoreCase):
                    if (LayerNameParser.Parse(atRule) is not { } layerNames)
                    {
                        break;
                    }

                    index.HasMediaLayers |= conditions.Any(static condition => condition.Kind == RuleConditionKind.Media);
                    if (!atRule.HasBlock)
                    {
                        foreach (var name in layerNames)
                        {
                            index.LayerPaths.Add((Combine(currentLayerPath, name), conditions));
                        }
                        break;
                    }

                    string layerPath;
                    if (layerNames.Count == 0)
                    {
                        layerPath = Combine(
                            currentLayerPath,
                            "__anon" + System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(atRule).ToString());
                    }
                    else
                    {
                        layerPath = Combine(currentLayerPath, layerNames[0]);
                    }

                    index.LayerPaths.Add((layerPath, conditions));
                    IndexRules(
                        index,
                        atRule.Rules,
                        log,
                        layerPath,
                        selectors.InGroup(atRule),
                        conditions,
                        scope,
                        ref sourceOrder);
                    break;
                case AtRule atRule when atRule.Name.Equals("scope", StringComparison.OrdinalIgnoreCase):
                    if (ParseScope(atRule.Prelude, selectors, scope, index.Owner, log) is not { } inner)
                    {
                        break;
                    }

                    foreach (var bound in (ReadOnlySpan<SelectorList?>)[inner.Start, inner.End])
                    {
                        if (bound is not null)
                        {
                            index.SelectorLists.Add(bound);
                            index.Dependencies.AddScopeBound(bound);
                        }
                    }

                    IndexRules(
                        index,
                        atRule.Rules,
                        log,
                        currentLayerPath,
                        // CSS Cascade 6 §2. An imported sheet is scoped,
                        // but its own top-level selectors remain absolute.
                        atRule.FromImport ? SelectorParseContext.ForRules(atRule.Rules) : selectors.InScope(),
                        conditions,
                        inner,
                        ref sourceOrder);
                    break;
                case AtRule at when selectors.Nesting is null || selectors.ScopeAnchors:
                    if (KeyframesParser.TryParse(at, out var keyframes) && keyframes is not null)
                    {
                        index.Keyframes.Add(new(keyframes, currentLayerPath, conditions));
                        index.HasMediaKeyframes |= conditions.Any(static condition => condition.Kind == RuleConditionKind.Media);
                    }
                    else if (CounterStyleParser.TryParse(at, out var counter) && counter is not null)
                    {
                        index.CounterStyles.Add(new(counter, currentLayerPath, conditions));
                    }
                    else if (at.Name == "position-try" && Cssom.CssomPositionTryRule.NameOf(at) is { } optionName)
                    {
                        index.PositionRules.Add(new(PositionDefinition.Parse(optionName, at), currentLayerPath, conditions));
                    }
                    else if (FontFeatureValues.Parse(at) is { } features)
                    {
                        index.FontFeatures.Add(new(features, currentLayerPath, conditions));
                    }
                    else if (CustomFunction.Parse(at) is { } definition)
                    {
                        index.Functions.Add(new(definition, currentLayerPath, conditions));
                        IndexFunctionQueries(index, at.Rules);
                    }
                    else if (PropertiesValues.PropertyDefinitionParser.TryParse(at, out var property) && property is not null)
                    {
                        index.RegisteredProperties.Add(new(property, currentLayerPath, conditions));
                    }
                    break;
            }
        }
    }

    private static ScopeCondition? ParseScope(
        IReadOnlyList<CssComponentValue> prelude,
        SelectorParseContext selectors,
        ScopeCondition? parent,
        Element? owner,
        ILogger log)
    {
        try
        {
            var (start, end) = ScopePrelude.Parse(prelude, selectors, forCssom: false);
            // An implicit scope nested inside a style rule starts at the
            // parent selector's subjects.
            if (start is null && selectors is { ScopeAnchors: false, Nesting: { } nesting })
            {
                start = new SelectorList([new ComplexSelector([new(new CompoundSelector([nesting]), SelectorCombinator.None)])]);
            }
            return new ScopeCondition(start, end, parent, owner);
        }
        catch (FormatException ex)
        {
            StyleEngineLog.InvalidSelector(log, ex.Message);
            return null;
        }
    }

    private static RuleCondition[] AppendCondition(
        IReadOnlyList<RuleCondition> conditions,
        RuleCondition condition)
    {
        var next = new RuleCondition[conditions.Count + 1];
        for (var i = 0; i < conditions.Count; i++)
        {
            next[i] = conditions[i];
        }

        next[^1] = condition;
        return next;
    }

    public bool MatchMedia(string query) => MatchMedia(query, _mediaContext);

    public bool MatchMedia(string query, MediaContext ctx)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(ctx);
        // Reuse the full CSS parser so `(...)` becomes a CssSimpleBlock.
        var sheet = CssParser.ParseStyleSheet($"@media {query} {{ }}");
        var at = sheet.Rules.OfType<AtRule>().FirstOrDefault();
        if (at is null)
        {
            return false;
        }

        var list = MediaQueryParser.ParseList(at.Prelude);
        return MediaQueryEvaluator.Evaluate(list, ctx);
    }

    public IReadOnlyDictionary<string, int> GetLayersForOrigin(StyleOrigin origin)
        => _layerOrders[origin].AllLayers;

    public ComputedStyle Compute(Element element)
        => Compute(element, context: null, cache: null);

    public ComputedStyle Compute(Element element, SelectorMatchContext? context)
        => Compute(element, context, cache: null);

    /// <summary>
    /// The animation/transition compositor wired to this engine's
    /// <see cref="AnimationEngine"/> and <see cref="TransitionEngine"/>. Lives on
    /// the <see cref="AnimationTimeline"/>, so its per-element snapshots survive
    /// relayouts (a re-cascade with the same declarations does not restart
    /// playback or re-trigger transitions).
    /// </summary>
    public AnimationCompositor Compositor => _timeline.Compositor;

    /// <summary>
    /// Compute the static cascade for <paramref name="element"/> and overlay
    /// the current animation + transition samples at clock
    /// <paramref name="nowMs"/>. Equivalent to
    /// <c>Compositor.Compose(element, Compute(element, context, cache), nowMs)</c>.
    /// Returns the static <see cref="ComputedStyle"/> unchanged when no
    /// animation or transition affects the element. <paramref name="parentFrame"/>,
    /// when given, is the parent's style for this frame, whose font the
    /// element's font-relative values follow, and
    /// <paramref name="rootFrame"/> the root's font for this frame, which its
    /// rem and rlh values follow.
    /// </summary>
    public ComputedStyle ComputeWithAnimations(
        Element element,
        double nowMs,
        SelectorMatchContext? context = null,
        CascadeCache? cache = null,
        ComputedStyle? parentFrame = null,
        RootFontFrame? rootFrame = null)
    {
        var staticStyle = Compute(element, context, cache);
        return Compositor.Compose(element, staticStyle, nowMs, parentFrame, rootFrame);
    }

    /// <summary>The root font of <paramref name="frame"/>, the root element's style for one frame.</summary>
    public static RootFontFrame RootFontOf(ComputedStyle frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        return new RootFontFrame(frame.LengthContext.FontSizePx, frame.LengthContext.LineHeightPx)
        {
            Metrics = frame.LengthContext.RootMetrics,
        };
    }

    /// <summary>
    /// True when <paramref name="frame"/>, a style for one frame, has a font
    /// other than <paramref name="staticStyle"/>'s, so its descendants'
    /// font-relative values change with it.
    /// </summary>
    public static bool FontDiffers(ComputedStyle frame, ComputedStyle staticStyle)
    {
        ArgumentNullException.ThrowIfNull(frame);
        ArgumentNullException.ThrowIfNull(staticStyle);
        return !ReferenceEquals(frame, staticStyle) && !frame.LengthContext.Equals(staticStyle.LengthContext);
    }

    /// <summary>
    /// True when <paramref name="frame"/>, a style for one frame, gives its
    /// children other values than <paramref name="staticStyle"/> does: a
    /// different font, or any property value a child may take by inheritance
    /// or the <c>inherit</c> keyword.
    /// </summary>
    public static bool FrameDiffers(ComputedStyle frame, ComputedStyle staticStyle)
    {
        ArgumentNullException.ThrowIfNull(frame);
        ArgumentNullException.ThrowIfNull(staticStyle);
        if (ReferenceEquals(frame, staticStyle))
        {
            return false;
        }

        if (!frame.LengthContext.Equals(staticStyle.LengthContext))
        {
            return true;
        }

        foreach (var property in PropertyRegistry.Ids)
        {
            if (!ReferenceEquals(frame.Get(property), staticStyle.Get(property)))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Brings the style of every element of <paramref name="root"/>'s flat
    /// tree up to date in <paramref name="cache"/>, so later
    /// <see cref="Compute(Element, SelectorMatchContext?, CascadeCache?)"/>
    /// calls are cache hits. Elements of one depth depend only on the depth
    /// above, so each depth is cascaded in parallel.
    /// </summary>
    /// <remarks>
    /// A small depth runs on the calling thread, where parallel setup costs
    /// more than the work. Matching only reads the engine's sheets and indexes.
    /// </remarks>
    public void PrecomputeTree(Element root, CascadeCache cache, SelectorMatchContext? context = null)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(cache);
        context ??= InteractionContext;
        SyncInteraction(cache, context, root.OwnerDocument);

        // Group the flat tree descendants by depth (relative to root). Root is
        // level 0. An element inherits from its flat tree parent, which is one
        // level up. The walk also reads every slot assignment on this thread,
        // before the levels run in parallel.
        var elements = new List<Element> { root };
        var ends = new List<int>();
        for (var start = 0; start < elements.Count;)
        {
            var end = elements.Count;
            ends.Add(end);
            for (; start < end; start++)
            {
                foreach (var child in FlatTree.Children(elements[start]))
                {
                    if (child is Element element)
                    {
                        elements.Add(element);
                    }
                }
            }
        }

        var pass = (context ?? SelectorMatchContext.Default).ForPass();
        var first = 0;
        foreach (var end in ends)
        {
            if (end - first < 12)
            {
                for (var i = first; i < end; i++)
                {
                    ComputeInPass(elements[i], pass, cache);
                }
            }
            else
            {
                Parallel.For(first, end, i => ComputeInPass(elements[i], pass, cache));
            }

            first = end;
        }
    }

    /// <summary>
    /// Computes the style of <paramref name="element"/> under the pseudo-class
    /// state of <paramref name="context"/>, or of <see cref="InteractionContext"/>
    /// when it is null.
    /// </summary>
    /// <remarks>
    /// <paramref name="cache"/> keeps the styles of the elements cascaded, so
    /// ancestors and later calls reuse them. Calls with one cache take one
    /// context at a time: a call whose context holds other hover, focus,
    /// active or target state first restyles the elements that state reaches.
    /// </remarks>
    public ComputedStyle Compute(Element element, SelectorMatchContext? context, CascadeCache? cache)
    {
        ArgumentNullException.ThrowIfNull(element);
        context ??= InteractionContext;
        if (cache is not null)
        {
            SyncInteraction(cache, context, element.OwnerDocument);
            if (cache.TryGet(element, out var cached))
            {
                return cached;
            }
        }

        return ComputeInPass(element, context?.ForPass(), cache);
    }

    /// <summary>
    /// Marks the retained styles in <paramref name="cache"/> that
    /// <paramref name="changes"/>, a complete list of the changes to the
    /// cache's document since its last cascade, can alter. The next cascade
    /// recomputes those, and the descendants whose inherited values change.
    /// </summary>
    public void InvalidateStyles(CascadeCache cache, IReadOnlyList<StyleChange> changes)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(changes);
        if (changes.Count == 0)
        {
            return;
        }

        lock (cache.Sync)
        {
            cache.BeginInvalidation();
            var invalidator = NewInvalidator(cache);
            foreach (var change in changes)
            {
                invalidator.Apply(change);
            }
        }
    }

    /// <summary>
    /// Marks the retained styles in <paramref name="cache"/> that can differ
    /// from what this engine computes now, for <paramref name="document"/>
    /// whose styles the cache holds as an engine with
    /// <paramref name="styledWith"/> computed them. <paramref name="changes"/>
    /// lists the document's changes since; when <paramref name="changesComplete"/>
    /// is false it does not, and every element matches again.
    /// </summary>
    public void InvalidateSince(
        CascadeCache cache, Document document, RuleInputs styledWith, bool changesComplete, IReadOnlyList<StyleChange> changes)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(styledWith);
        ArgumentNullException.ThrowIfNull(changes);
        if (!changesComplete)
        {
            InvalidateAllStyles(cache, document);
            return;
        }

        if (!HasRuleInputs(styledWith))
        {
            if (RuleInputChangeRoots(styledWith, document) is not { } roots)
            {
                InvalidateAllStyles(cache, document);
                return;
            }

            InvalidateSubtrees(cache, roots);
        }

        InvalidateStyles(cache, changes);
    }

    /// <summary>Marks the retained styles of each root and its descendants
    /// in <paramref name="cache"/>.</summary>
    public void InvalidateSubtrees(CascadeCache cache, IEnumerable<Element> roots)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(roots);
        lock (cache.Sync)
        {
            cache.BeginInvalidation();
            var invalidator = NewInvalidator(cache);
            foreach (var root in roots)
            {
                invalidator.Subtree(root);
            }
        }
    }

    /// <summary>Marks every retained style in <paramref name="cache"/>, for
    /// changes no list describes, and drops the styles of elements that left
    /// <paramref name="document"/>. A restyled element whose style comes out
    /// equal keeps its style object.</summary>
    public void InvalidateAllStyles(CascadeCache cache, Document document)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(document);
        lock (cache.Sync)
        {
            cache.BeginInvalidation();
            cache.RemoveDisconnected(document);
            NewInvalidator(cache).Document();
        }
    }

    /// <summary>Whether <paramref name="a"/> and <paramref name="b"/> give
    /// selector matching the same hover, focus, active and target state.</summary>
    public static bool SameInteractionState(SelectorMatchContext? a, SelectorMatchContext? b)
        => ReferenceEquals(a, b) || InteractionState.Of(a).Matches(b);

    /// <summary>The cascade work this engine has done.</summary>
    public StyleWorkCounts WorkCounts => _work.Snapshot;

    private readonly StyleWorkCounter _work = new();

    private StyleInvalidator NewInvalidator(CascadeCache cache) => new(Dependencies, cache, _work)
    {
        UsesAttr = _usesAttr,
        ReadsStyleAttribute = _referencedAttributes.Contains("style"),
    };

    // The interaction state is a matching input: a cache matched under other
    // state restyles the elements whose pseudo-classes the difference flips.
    private void SyncInteraction(CascadeCache cache, SelectorMatchContext? context, Document? document)
    {
        if (cache.Interaction is { } bound && bound.Matches(context))
        {
            return;
        }

        lock (cache.Sync)
        {
            var before = cache.Interaction;
            if (before is not null && before.Matches(context))
            {
                return;
            }

            var after = InteractionState.Of(context);
            if (before is not null && cache.Count != 0)
            {
                cache.BeginInvalidation();
                NewInvalidator(cache).Interaction(before, after, document);
            }

            cache.Interaction = after;
        }
    }

    private ComputedStyle ComputeInPass(Element element, SelectorMatchContext? pass, CascadeCache? cache)
    {
        try
        {
            // A style query reads already-computed ancestors within this pass.
            return ComputeWithAncestors(element, pass, cache ?? (_hasStyleQueries ? new CascadeCache() : null));
        }
        catch (Exception ex)
        {
            Activity.Current?.SetStatus(ActivityStatusCode.Error, ex.Message);
            throw;
        }
    }

    private ComputedStyle ComputeWithAncestors(Element element, SelectorMatchContext? context, CascadeCache? cache)
    {
        var lookup = RetainedLookup.Missing;
        ComputedStyle? retained = null;
        ComputedStyle? retainedParent = null;
        if (cache is not null)
        {
            lookup = cache.Lookup(element, out retained, out retainedParent);
            if (lookup == RetainedLookup.Current)
            {
                return retained!;
            }
        }

        // CSS Cascade 5 §7.2: inheritance follows the flat tree.
        var parent = FlatTree.InheritanceParent(element);
        var parentStyle = parent is null
            ? null
            : ComputeWithAncestors(parent, context, cache);

        // A style whose own matches hold stays valid while it inherits from the
        // same parent style object.
        if (lookup == RetainedLookup.Stale && ReferenceEquals(retainedParent, parentStyle) && (!_hasStyleQueries || !cache!.ReadsStyleQuery(element)))
        {
            cache!.Revalidate(element);
            return retained!;
        }

        var tree = element.GetRootNode(default) as ShadowRoot;
        var computed = Compute(element, parentStyle, tree, context, cache);
        return cache is null
            ? computed
            : Retain(cache, element, retained, computed, parentStyle, rematched: lookup == RetainedLookup.Dirty);
    }

    // Keeps the retained style object when the new style equals it, so the
    // element's descendants, which inherited from it, stay valid.
    private ComputedStyle Retain(
        CascadeCache cache, Element element, ComputedStyle? retained, ComputedStyle computed, ComputedStyle? parentStyle, bool rematched)
    {
        if (retained is not null && !ReferenceEquals(retained, computed) && !retained.SameComputation(computed))
        {
            cache.NoteRestyled(element, retained, computed);
            if (element is { Namespace: Element.HtmlNamespace, LocalName: "select" }
                && HasBaseAppearance(retained) != HasBaseAppearance(computed))
            {
                // An optgroup can keep its style when its select changes appearance.
                // Its options still need to match a different set of UA rules.
                foreach (var option in HtmlFormControls.Options(element))
                {
                    cache.MarkDirty(option);
                }
            }
        }
        else if (retained is not null)
        {
            computed = retained;
            if (rematched && Dependencies.UsesPseudoElements)
            {
                cache.NoteRematched(element, retained);
            }
        }

        cache.Set(element, computed, parentStyle);
        return computed;
    }

    public void Invalidate(Element root)
    {
        ArgumentNullException.ThrowIfNull(root);
    }

    /// <summary>
    /// Compute the cascade for a pseudo-element (<c>::before</c>/<c>::after</c>/
    /// <c>::marker</c>) of <paramref name="element"/>. Only rules whose selector
    /// targets the same pseudo-element contribute; inherited properties are
    /// resolved from the originating element's own <paramref name="elementStyle"/>
    /// (CSS Pseudo 4 §3.1 — a pseudo-element inherits from its originating
    /// element). The pseudo-element can have a style without generating a box.
    /// </summary>
    public ComputedStyle? ComputePseudoElement(
        Element element,
        PseudoElement pseudo,
        ComputedStyle elementStyle,
        SelectorMatchContext? baseContext = null)
        => ComputePseudoElement(element, pseudo, elementStyle, baseContext, argument: null);

    /// <summary>Compute a pseudo-element with a decoded selector argument,
    /// such as a custom highlight name. Keep the interaction state of its origin.</summary>
    public ComputedStyle? ComputePseudoElement(
        Element element,
        PseudoElement pseudo,
        ComputedStyle elementStyle,
        SelectorMatchContext? baseContext,
        string? argument)
    {
        ArgumentNullException.ThrowIfNull(element);
        ArgumentNullException.ThrowIfNull(elementStyle);

        var context = PseudoContext(baseContext ?? InteractionContext ?? SelectorMatchContext.Default, pseudo, argument, elementStyle);
        return Compute(element, parentStyle: elementStyle, element.GetRootNode(default) as ShadowRoot, context, sharing: null);
    }

    private static SelectorMatchContext PseudoContext(
        SelectorMatchContext b, PseudoElement pseudo, string? argument, ComputedStyle? elementStyle, PseudoElement? origin = null)
        => new()
        {
            HoveredElement = b.HoveredElement,
            ActiveElement = b.ActiveElement,
            FocusedElement = b.FocusedElement,
            FocusVisible = b.FocusVisible,
            TargetElement = b.TargetElement,
            ScopeElement = b.ScopeElement,
            DocumentUrl = b.DocumentUrl,
            VisitedHrefs = b.VisitedHrefs,
            PseudoElement = pseudo,
            PseudoOrigin = origin,
            PseudoElementArgument = argument ?? b.PseudoElementArgument,
            WritingMode = (elementStyle?.Get(PropertyId.WritingMode) as CssKeyword)?.Name,
            Direction = (elementStyle?.Get(PropertyId.Direction) as CssKeyword)?.Name,
            PseudoElementClasses = b.PseudoElementClasses,
            PseudoElementIsOnlyChild = b.PseudoElementIsOnlyChild,
            PseudoElementIsCurrent = b.PseudoElementIsCurrent,
        };

    /// <summary>
    /// Compute a pseudo-element only when it can generate a layout box through a
    /// matching <c>content</c> declaration. CSSOM callers that need the computed
    /// pseudo style should use <see cref="ComputePseudoElement(Element, PseudoElement, ComputedStyle, SelectorMatchContext)"/>.
    /// </summary>
    public ComputedStyle? ComputeGeneratedPseudoElement(
        Element element,
        PseudoElement pseudo,
        ComputedStyle elementStyle,
        SelectorMatchContext? baseContext = null)
    {
        ArgumentNullException.ThrowIfNull(element);
        ArgumentNullException.ThrowIfNull(elementStyle);

        var pseudoContext = PseudoContext(baseContext ?? InteractionContext ?? SelectorMatchContext.Default, pseudo, null, elementStyle);
        var tree = element.GetRootNode(default) as ShadowRoot;
        return HasMatchingPseudoContentDeclaration(element, pseudo, tree, pseudoContext)
            ? Compute(element, parentStyle: elementStyle, tree, pseudoContext, sharing: null)
            : null;
    }

    /// <summary>
    /// The style of <paramref name="element"/>'s <c>::marker</c>. It exists
    /// without a <c>content</c> rule, and only the properties CSS Lists 3
    /// §3.1.1 allows on a marker take values from its rules. The rest inherit
    /// from the list item or take their initial values.
    /// </summary>
    public ComputedStyle ComputeMarkerPseudoElement(Element element, ComputedStyle elementStyle, SelectorMatchContext? baseContext = null)
        => ComputePseudoElement(element, PseudoElement.Marker, elementStyle, baseContext)!;

    /// <summary>Compute a list marker that belongs to <c>::before</c> or
    /// <c>::after</c>. It inherits from that pseudo-element and matches
    /// only selectors that include the originating pseudo-element.</summary>
    public ComputedStyle ComputeNestedMarkerPseudoElement(Element element, PseudoElement origin, ComputedStyle originStyle)
    {
        ArgumentNullException.ThrowIfNull(element);
        ArgumentNullException.ThrowIfNull(originStyle);
        if (origin is not (PseudoElement.Before or PseudoElement.After))
        {
            throw new ArgumentOutOfRangeException(nameof(origin));
        }
        var context = PseudoContext(InteractionContext ?? SelectorMatchContext.Default, PseudoElement.Marker, null, originStyle, origin);
        return Compute(element, originStyle, element.GetRootNode(default) as ShadowRoot, context, sharing: null);
    }

    private static readonly CssKeyword NoGeneratedContent = new("none");

    private static readonly CssKeyword OutsideMarkerDisplay = new("inline-block");
    private static readonly CssKeyword NormalJustification = new("normal");

    // CSS Align 3 §7.1: only legacy alignment passes through a bare legacy value.
    internal static CssValue LegacyJustification(ComputedStyle? parentStyle)
        => parentStyle?.Get(PropertyId.JustifyItems) is CssValueList { Values: [CssKeyword { Name: "legacy" }, _] } alignment
            ? alignment : NormalJustification;

    /// <summary><paramref name="style"/> with every property a marker does
    /// not accept reset to what it inherits from <paramref name="itemStyle"/>
    /// or its initial value.</summary>
    public static ComputedStyle LimitToMarkerProperties(ComputedStyle style, ComputedStyle itemStyle)
    {
        var allowed = new Dictionary<PropertyId, CssValue>();
        foreach (var id in PseudoProperties.MarkerProperties)
        {
            allowed[id] = style.Get(id);
        }

        if (itemStyle.Get(PropertyId.ListStylePosition) is CssKeyword { Name: "outside" }
            && !CssDisplay.IsInlineListItem(itemStyle.Get(PropertyId.Display)))
        {
            allowed[PropertyId.Display] = OutsideMarkerDisplay;
        }

        return itemStyle.ForAnonymousChild().WithOverrides(allowed);
    }

    /// <summary>Whether any attached stylesheet can style an initial letter.</summary>
    public bool HasFirstLetterRules => Dependencies.TargetsPseudoElement(PseudoElement.FirstLetter);

    public bool HasFirstLineRules => Dependencies.TargetsPseudoElement(PseudoElement.FirstLine);

    /// <summary>CSS Pseudo 4 §2.1. Recompute an inline descendant against
    /// its first-line parent without replacing its ordinary cached style.</summary>
    public ComputedStyle ComputeFirstLineChild(Element element, ComputedStyle lineParent)
    {
        ArgumentNullException.ThrowIfNull(element);
        ArgumentNullException.ThrowIfNull(lineParent);
        return Compute(element, lineParent, element.GetRootNode(default) as ShadowRoot, InteractionContext, sharing: null);
    }

    /// <summary>Whether an author rule targets this pseudo-element.</summary>
    public bool HasAuthorPseudoElementRule(Element element, PseudoElement pseudo)
        => HasPseudoElementRule(element, pseudo, authorOnly: true);

    /// <summary>Whether a matching author rule for the pseudo-element declares <c>content</c>, which a
    /// <c>::before</c> or <c>::after</c> needs to generate a box.</summary>
    public bool HasAuthorPseudoContentRule(Element element, PseudoElement pseudo)
        => HasPseudoElementRule(element, pseudo, authorOnly: true, contentOnly: true);

    /// <summary>Whether a matching rule targets the pseudo-element in the
    /// requested origins, including the element's shadow tree.</summary>
    public bool HasPseudoElementRule(Element element, PseudoElement pseudo, bool authorOnly)
        => HasPseudoElementRule(element, pseudo, authorOnly, contentOnly: false);

    private bool HasPseudoElementRule(Element element, PseudoElement pseudo, bool authorOnly, bool contentOnly)
    {
        ArgumentNullException.ThrowIfNull(element);
        if (!Dependencies.TargetsPseudoElement(pseudo))
        {
            return false;
        }

        var b = InteractionContext ?? SelectorMatchContext.Default;
        var context = new SelectorMatchContext
        {
            HoveredElement = b.HoveredElement,
            ActiveElement = b.ActiveElement,
            FocusedElement = b.FocusedElement,
            TargetElement = b.TargetElement,
            ScopeElement = b.ScopeElement,
            DocumentUrl = b.DocumentUrl,
            VisitedHrefs = b.VisitedHrefs,
            PseudoElement = pseudo,
        };
        return HasMatchingPseudoRule(element, pseudo, element.GetRootNode(default) as ShadowRoot, context, contentOnly, authorOnly);
    }

    private bool HasMatchingPseudoContentDeclaration(
        Element element,
        PseudoElement pseudo,
        ShadowRoot? tree,
        SelectorMatchContext context)
        => HasMatchingPseudoRule(element, pseudo, tree, context, contentOnly: true, authorOnly: false);

    private bool HasMatchingPseudoRule(
        Element element,
        PseudoElement pseudo,
        ShadowRoot? tree,
        SelectorMatchContext context,
        bool contentOnly,
        bool authorOnly)
    {
        var scratch = MatchScratch.Rent();
        try
        {
            return HasMatchingPseudoRule(element, pseudo, tree, context, contentOnly, authorOnly, scratch.Entries, scratch.Seen);
        }
        finally
        {
            MatchScratch.Return(scratch);
        }
    }

    private bool HasMatchingPseudoRule(
        Element element,
        PseudoElement pseudo,
        ShadowRoot? tree,
        SelectorMatchContext context,
        bool contentOnly,
        bool authorOnly,
        List<SelectorIndexEntry<IndexedStyleRule>> selectorScratch,
        HashSet<int> selectorScratchSeen)
    {
        var treeContext = context.WithShadowHost(tree?.Host);

        foreach (var sheet in _documentSheets)
        {
            if ((tree is null || sheet.Origin != StyleOrigin.Author)
                && (!authorOnly || sheet.Origin == StyleOrigin.Author)
                && SheetMatchesPseudo(sheet, element, pseudo, treeContext, contentOnly, selectorScratch, selectorScratchSeen))
            {
                return true;
            }
        }

        if (tree is not null && _shadowScopes.TryGetValue(tree, out var treeScope))
        {
            foreach (var sheet in treeScope.Sheets)
            {
                if (SheetMatchesPseudo(sheet, element, pseudo, treeContext, contentOnly, selectorScratch, selectorScratchSeen))
                {
                    return true;
                }
            }
        }

        if (element.ShadowRoot is { } hosted && _shadowScopes.TryGetValue(hosted, out var hostedScope))
        {
            var hostContext = context.WithShadowHost(element);
            foreach (var sheet in hostedScope.Sheets)
            {
                if (SheetMatchesPseudo(sheet, element, pseudo, hostContext, contentOnly, selectorScratch, selectorScratchSeen))
                {
                    return true;
                }
            }
        }

        // The index keys a projected rule by the slot or host. A generated
        // box on a part or assigned element can take content from that rule.
        if (!Dependencies.UsesSlotted && !(tree is not null && Dependencies.UsesParts))
        {
            return false;
        }

        var projected = MatchedStyleKey.Rent();
        try
        {
            GatherProjectedRules(element, tree, context, projected, selectorScratch, selectorScratchSeen,
                cache: null, includeOwnParts: true);
            for (var i = 0; i < projected.Count; i++)
            {
                ref readonly var block = ref projected[i];
                if ((!authorOnly || block.Origin == StyleOrigin.Author) && (!contentOnly || DeclaresContent(block.Declarations)))
                {
                    return true;
                }
            }
            return false;
        }
        finally
        {
            MatchedStyleKey.Return(projected);
        }
    }

    private bool SheetMatchesPseudo(
        StyleSheet sheet,
        Element element,
        PseudoElement pseudo,
        SelectorMatchContext context,
        bool contentOnly,
        List<SelectorIndexEntry<IndexedStyleRule>> selectorScratch,
        HashSet<int> selectorScratchSeen)
    {
        if (!_sheetIndexes.TryGetValue(sheet, out var sheetIndex))
        {
            return false;
        }

        (contentOnly ? sheetIndex.ContentSelectors : sheetIndex.Selectors).GetCandidates(
            element,
            selectorScratch,
            selectorScratchSeen,
            filterPseudoElement: true,
            pseudoElement: pseudo);

        foreach (var entry in selectorScratch)
        {
            var indexedRule = entry.Value;
            if (ConditionsMatch(indexedRule.Conditions, element, context)
                && ScopeProximity(indexedRule.Scope, entry.Selector, element, context) is not null)
            {
                return true;
            }
        }

        return false;
    }

    private static bool RuleDeclaresContent(StyleRule rule)
        => DeclaresContent(rule.Declarations);

    private static bool DeclaresContent(IReadOnlyList<CssDeclaration> declarations)
    {
        foreach (var declaration in declarations)
        {
            if (declaration.Name.Equals("content", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    // `tree` is the shadow root of the element's tree, or null when the
    // element is not in a shadow tree.
    /// <summary>The style of <paramref name="element"/>, or of the pseudo-element
    /// <paramref name="context"/> names. With <paramref name="sharing"/>, an
    /// element whose matched declarations and parent style equal an earlier
    /// element's takes that element's style.</summary>
    private ComputedStyle Compute(
        Element element,
        ComputedStyle? parentStyle,
        ShadowRoot? tree,
        SelectorMatchContext? context,
        CascadeCache? sharing,
        CssResolutionContext? identifierLengths = null,
        CssResolutionContext? identifierFontLengths = null)
    {
        context ??= new SelectorMatchContext();
        var matched = MatchedStyleKey.Rent();
        var scratch = MatchScratch.Rent();
        try
        {
            scratch.Identifiers.Reset(identifierLengths, identifierFontLengths);
            scratch.Identifiers.Engine = this;
            scratch.Identifiers.Matching = context;
            scratch.Identifiers.Cache = sharing;
            scratch.Identifiers.Scope = tree;
            return Compute(element, parentStyle, tree, context, sharing, matched, scratch);
        }
        finally
        {
            MatchScratch.Return(scratch);
            MatchedStyleKey.Return(matched);
        }
    }

    // The candidate selectors of one sheet for one element, refilled per
    // sheet. One per thread, so matching allocates no lists of its own.
    private sealed class MatchScratch : ArbitrarySubstitution.ICustomRollback
    {
        private Dictionary<string, RollbackSearch<CustomPropertyValue>>? _customRollback;

        public IReadOnlyList<CssComponentValue>? Previous(string name, string keyword)
        {
            if (!CustomCandidates.TryGetValue(name, out var candidates))
            {
                return null;
            }
            _customRollback ??= new(StringComparer.Ordinal);
            if (!_customRollback.TryGetValue(name, out var search))
            {
                // A substitution can expose a second rollback after a
                // literal keyword. Replay the first exclusions only once.
                search = new(candidates);
                _customRollback.Add(name, search);
                var best = Strongest(candidates);
                while (best is not null && PropertyRegistry.CssWideKeyword(best.Value)
                    is ("revert" or "revert-layer" or "revert-rule") and var revert)
                {
                    best = search.Previous(revert);
                }
            }
            return search.Previous(keyword)?.Value;
        }

        [ThreadStatic]
        private static MatchScratch? t_free;

        public List<SelectorIndexEntry<IndexedStyleRule>> Entries { get; } = [];

        public HashSet<int> Seen { get; } = [];

        /// <summary>The declarations of each property. A property keeps its
        /// emptied list between elements, so an empty list means none.</summary>
        public Dictionary<PropertyId, List<CascadedValue>> Candidates { get; } = [];

        public Dictionary<string, List<CustomPropertyValue>> CustomCandidates { get; } = new(StringComparer.Ordinal);

        public CascadedValue?[] Winners { get; } = new CascadedValue?[PropertyRegistry.All.Count];

        public ArbitrarySubstitution.IdentifierContext Identifiers { get; } = new();

        /// <summary>A nested cascade on the same thread rents a new one.</summary>
        public static MatchScratch Rent()
        {
            var scratch = t_free ?? new MatchScratch();
            t_free = null;
            return scratch;
        }

        public static void Return(MatchScratch scratch)
        {
            scratch.Entries.Clear();
            scratch.Seen.Clear();
            foreach (var list in scratch.Candidates.Values)
            {
                list.Clear();
            }

            scratch.CustomCandidates.Clear();
            scratch._customRollback?.Clear();
            scratch.Identifiers.Reset(null, null);
            Array.Clear(scratch.Winners);
            t_free = scratch;
        }
    }

    private ComputedStyle Compute(
        Element element,
        ComputedStyle? parentStyle,
        ShadowRoot? tree,
        SelectorMatchContext context,
        CascadeCache? sharing,
        MatchedStyleKey matched,
        MatchScratch scratch)
    {
        t_containerRead = null;
        var selectorScratch = scratch.Entries;
        var selectorScratchSeen = scratch.Seen;

        if (context.PseudoElement is null)
        {
            PresentationalHints.AddTo(element, matched, PresentationAttributeLayerIndex, OwnTreeContextRank, UnscopedProximity);
        }

        // CSS Shadow 1 §3.2.1: the selectors of a sheet match within the
        // sheet's own tree. User agent and user sheets apply in every tree.
        var treeContext = context.WithShadowHost(tree?.Host);
        foreach (var sheet in _documentSheets)
        {
            if (tree is not null && sheet.Origin == StyleOrigin.Author)
            {
                continue;
            }

            if (_sheetIndexes.TryGetValue(sheet, out var sheetIndex))
            {
                GatherFromIndexedRules(
                    sheetIndex,
                    sheet.Origin,
                    element,
                    treeContext,
                    matched,
                    _layerOrders[sheet.Origin],
                    OwnTreeContextRank,
                    selectorScratch,
                    selectorScratchSeen, sharing);
                if (ReferenceEquals(sheet, s_userAgentSheet)
                    && ContextStyleSheet(element, parentStyle, context, sharing) is { } extraSheet)
                {
                    GatherFromIndexedRules(
                        IndexFor(extraSheet, _loggerFactory),
                        sheet.Origin,
                        element,
                        treeContext,
                        matched,
                        _layerOrders[sheet.Origin],
                        OwnTreeContextRank,
                        selectorScratch,
                        selectorScratchSeen, sharing);
                }
                if (ReferenceEquals(sheet, s_userAgentSheet) && element.OwnerDocument?.Mode == QuirksMode.Quirks)
                {
                    GatherFromIndexedRules(
                        IndexFor(s_quirksSheet, _loggerFactory),
                        sheet.Origin,
                        element,
                        treeContext,
                        matched,
                        _layerOrders[sheet.Origin],
                        OwnTreeContextRank,
                        selectorScratch,
                        selectorScratchSeen, sharing);
                }
            }
        }

        if (tree is not null && _shadowScopes.TryGetValue(tree, out var treeScope))
        {
            var ownParts = Dependencies.UsesParts && element.GetAttribute("part") is { } part
                ? PartNames.Parse(part)
                : null;
            foreach (var sheet in treeScope.Sheets)
            {
                if (_sheetIndexes.TryGetValue(sheet, out var sheetIndex))
                {
                    GatherFromIndexedRules(
                        sheetIndex,
                        sheet.Origin,
                        element,
                        treeContext,
                        matched,
                        treeScope.Layers,
                        OwnTreeContextRank,
                        selectorScratch,
                        selectorScratchSeen, sharing, ownParts);
                }
            }
        }

        // A host also takes the :host rules of the shadow tree it hosts.
        if (element.ShadowRoot is { } hosted && _shadowScopes.TryGetValue(hosted, out var hostedScope))
        {
            var hostContext = context.WithShadowHost(element);
            foreach (var sheet in hostedScope.Sheets)
            {
                if (_sheetIndexes.TryGetValue(sheet, out var sheetIndex))
                {
                    GatherFromIndexedRules(
                        sheetIndex,
                        sheet.Origin,
                        element,
                        hostContext,
                        matched,
                        hostedScope.Layers,
                        HostedTreeContextRank,
                        selectorScratch,
                        selectorScratchSeen, sharing);
                }
            }
        }

        GatherProjectedRules(element, tree, context, matched, selectorScratch, selectorScratchSeen,
            sharing, includeOwnParts: false);

        // A style attribute styles its element only, not the element's
        // pseudo-elements (CSS Style Attributes §3).
        var styleAttribute = context.PseudoElement is null ? element.GetAttribute("style") : null;
        if (!HasIntrinsicSizeObservation && styleAttribute is not null
            && (styleAttribute.Contains("contain-intrinsic-", StringComparison.OrdinalIgnoreCase)
                || styleAttribute.Contains("content-visibility", StringComparison.OrdinalIgnoreCase)))
        {
            HasIntrinsicSizeObservation = true;
        }

        // A block that a script edit changed is the inline style itself. Its
        // attribute text can be empty or parse to other declarations, so the
        // block's own text stands for it from here on.
        string? inlineStyle = null;
        IReadOnlyList<CssDeclaration>? inlineDeclarations = null;
        if (styleAttribute is not null && Cssom.InlineStyleDeclaration.TryGetEdited(element, out var edited))
        {
            if (edited.Declarations.Count > 0 && Cssom.InlineStylePolicy.Allows(element, InlineStyleKind.StyleAttribute, styleAttribute))
            {
                inlineDeclarations = edited.Declarations;
                inlineStyle = edited.CascadeKey;
            }
        }
        else if (!string.IsNullOrWhiteSpace(styleAttribute)
            && Cssom.InlineStylePolicy.Allows(element, InlineStyleKind.StyleAttribute, styleAttribute))
        {
            inlineStyle = styleAttribute;
        }

        // CSS Position 4 §3.1 applies to the element and its backdrop, not to
        // the originating element's other pseudo-elements.
        var layerDocument = element.OwnerDocument;
        var inTopLayer = layerDocument?.ContainsTopLayer(element) == true;
        var topLayer = context.PseudoElement is null or PseudoElement.Backdrop
            && inTopLayer && element.RenderedInTopLayer && layerDocument?.DocumentElement != element;

        // Top layer membership, SVG presentation attributes, attr() reads,
        // earlier URL bases and query container sizes are absent from the key.
        var shareable = sharing is not null && context.PseudoElement is null && element.Namespace != SvgNamespace
            && !topLayer && t_containerRead is null
            && !matched.ReadsAttributes
            && (inlineStyle is null || !inlineStyle.Contains('(')
                || (!inlineStyle.Contains("attr(", StringComparison.OrdinalIgnoreCase)
                    && UsesCurrentBase(element, inlineDeclarations)));
        if (shareable)
        {
            matched.Complete(parentStyle, tree, inlineStyle);
            if (sharing!.TryGetMatched(matched, out var shared))
            {
                _work.Shared();
                return shared;
            }
        }

        if (sharing is not null)
        {
            _work.Cascaded();
        }

        var allCandidates = scratch.Candidates;
        var customCandidates = scratch.CustomCandidates;
        var inheritedCustomProperties = parentStyle?.CustomProperties ?? s_emptyCustomProperties;
        var order = 0;
        if (context.PseudoElement is null && element.Namespace == SvgNamespace)
        {
            AddPresentationAttributes(element, allCandidates, customCandidates, ref order);
        }

        var restricted = PseudoProperties.RestrictedSet(context.PseudoElement);
        for (var i = 0; i < matched.Count; i++)
        {
            ref readonly var block = ref matched[i];
            AddDeclarations(
                element,
                block.Declarations,
                block.Origin,
                inline: false,
                block.Specificity,
                allCandidates,
                customCandidates,
                ref order,
                block.LayerIndex,
                block.LayerPath,
                block.ContextRank,
                block.ScopeProximity,
                restricted);
        }

        if (inlineStyle is not null)
        {
            var declarations = inlineDeclarations ?? new CssParser(inlineStyle).ParseDeclarationList();
            if (inlineStyle.Contains("attr(", StringComparison.OrdinalIgnoreCase))
            {
                // PrecomputeTree cascades a tree level on several threads.
                lock (_referencedAttributes)
                {
                    CollectAttrFunctionNames(declarations, _referencedAttributes);
                }
            }

            AddDeclarations(
                element,
                declarations,
                StyleOrigin.Author,
                inline: true,
                new Specificity(1, 0, 0),
                allCandidates,
                customCandidates,
                ref order,
                layerIndex: LayerOrder.UnlayeredIndex,
                layerPath: null,
                OwnTreeContextRank,
                UnscopedProximity);
        }

        // CSS Position 4 §3.3: adding an element to the top layer adds a
        // UA !important overlay: auto declaration targeting it. Requesting its
        // removal takes the rule away while the element stays pending.
        if (inTopLayer && context.PseudoElement is null && !layerDocument!.IsPendingTopLayerRemoval(element))
        {
            AddCandidate(allCandidates, PropertyId.Overlay, new CascadedValue(
                new CssKeyword("auto"),
                true,
                StyleOrigin.UserAgent,
                false,
                new Specificity(0, 0, 0),
                order++,
                LayerOrder.UnlayeredIndex)
            {
                RuleOrder = order,
                ContextRank = OwnTreeContextRank,
                ScopeProximity = UnscopedProximity,
            });
        }

        if (context.PseudoElement is null && element.Namespace == Element.HtmlNamespace
            && element.LocalName == "dialog" && HtmlDialog.NeedsModalTopLayerStyle(element))
        {
            AddDeclarations(
                element,
                s_dialogTopLayerDeclarations,
                StyleOrigin.UserAgent,
                false,
                new Specificity(0, 1, 1),
                allCandidates,
                customCandidates,
                ref order,
                LayerOrder.UnlayeredIndex,
                null,
                OwnTreeContextRank,
                UnscopedProximity,
                restricted);
        }

        var customWinners = customCandidates.Count == 0
            ? s_noDeclaredCustomProperties
            : new Dictionary<string, IReadOnlyList<CssComponentValue>>(StringComparer.Ordinal);
        foreach (var kvp in customCandidates)
        {
            customWinners[kvp.Key] = WinningCustomDeclaration(kvp.Value);
        }

        // Custom properties compute first: every other property may read them.
        scratch.Identifiers.Rollback = scratch;
        scratch.Identifiers.Inherited = inheritedCustomProperties;
        scratch.Identifiers.Registrations = CustomPropertyRegistrations;
        var customProperties = CustomPropertyCascade.Compute(
            inheritedCustomProperties,
            customWinners,
            CustomPropertyRegistrations,
            element,
            scratch.Identifiers);
        var substitution = new ArbitrarySubstitution.Scope(customProperties, element, CustomPropertyRegistrations, scratch.Identifiers);

        // CSS Logical Properties 1 §3.2: logical and physical properties that
        // resolve to the same physical edge cascade as if they were the same
        // property — declaration order across the pair determines the winner.
        // The flow-relative → physical mapping depends on the element's
        // computed `writing-mode` + `direction` (CSS Writing Modes §6), so
        // resolve those first, then copy each logical bucket's candidates into
        // its physical bucket and drop the logical bucket.
        var writingMode = ResolveKeywordEarly(PropertyId.WritingMode, allCandidates, parentStyle, "horizontal-tb", ref substitution);
        var direction = ResolveKeywordEarly(PropertyId.Direction, allCandidates, parentStyle, "ltr", ref substitution);
        MergeLogicalIntoPhysical(allCandidates, LogicalToPhysical(writingMode, direction));

        // Pick winners for each property.
        var winners = scratch.Winners;
        foreach (var kvp in allCandidates)
        {
            if (Strongest(kvp.Value) is { } best)
            {
                winners[(int)kvp.Key] = best;
            }
        }

        var values = new CssValue[PropertyRegistry.All.Count];
        List<PropertyId>? inheritedDependents = null;
        List<VarDependent>? varDependents = null;
        List<PropertyId>? inheritedVarDependents = null;
        ulong[]? inherited = null;
        ShadowRoot? animationScope = null;
        ShadowRoot? contentScope = null;
        AnchorNameScopes? anchorScopes = null;
        List<PropertyId>? importantPosition = null;
        var listScope = parentStyle?.NameScopes?.ListStyle;
        var readsSiblings = CustomPropertyRegistrations.Count != 0 && element.ParentNode is { } parent && TreeCounting.Observed(parent);
        foreach (var property in PropertyRegistry.Ids)
        {
            CssValue value;
            var cascaded = winners[(int)property];
            if (cascaded is not null)
            {
                value = ResolveSpecialKeywords(cascaded, property, parentStyle, allCandidates, ref substitution, out var source);
                if (cascaded.Important && winners[(int)PropertyId.PositionTryFallbacks] is not null
                    && Cssom.CssomPositionTryDescriptors.Allows(PropertyRegistry.Name(property)))
                {
                    (importantPosition ??= []).Add(property);
                }
                if (_shadowScopes.Count != 0 && (property is PropertyId.AnimationName or PropertyId.ListStyleType or PropertyId.Content
                    or PropertyId.AnchorName or PropertyId.PositionAnchor or PropertyId.AnchorScope or PropertyId.PositionTryFallbacks
                    || AnchorQueries.Contains(value)))
                {
                    var scope = parentStyle is not null && ReferenceEquals(value, parentStyle.Get(property))
                        ? parentStyle.NameScopes?.For(property)
                        : ReferenceScope(element, tree, source);
                    switch (property)
                    {
                        case PropertyId.AnimationName: animationScope = scope; break;
                        case PropertyId.ListStyleType: listScope = scope; break;
                        case PropertyId.Content: contentScope = scope; break;
                        default:
                            if (scope is not null && AnchorNameScopes.AppliesTo(property))
                            {
                                anchorScopes = new AnchorNameScopes(property, scope, anchorScopes);
                            }
                            break;
                    }
                }
                if (value is CssCalc or CssCalcSize or CssFunctionValue or CssValueList or CssUnsubstitutedColor)
                {
                    var bound = TreeCounting.Bind(value, element, source.ContextRank < OwnTreeContextRank);
                    readsSiblings |= !ReferenceEquals(bound, value);
                    value = bound;
                }

                if ((cascaded.Value as CssPendingSubstitution ?? source.Value as CssPendingSubstitution) is { } pending)
                {
                    (varDependents ??= []).Add(new VarDependent(property, pending, VarReferences.Of(pending.Values),
                        new Rollback(cascaded, [.. allCandidates[property]])));
                }
            }
            else if (PropertyRegistry.Inherits(property) && parentStyle is not null)
            {
                value = parentStyle.Get(property);
            }
            else
            {
                value = PropertyRegistry.InitialValue(property);
            }

            // A declared value is never the parent's instance, so the value
            // is the parent's only by inheritance or a CSS-wide keyword.
            if (parentStyle is not null && ReferenceEquals(value, parentStyle.Get(property))
                && (cascaded is null
                    ? PropertyRegistry.Inherits(property)
                    : cascaded.Value is CssKeyword { Name: "inherit" or "unset" or "revert" or "revert-layer" or "revert-rule" } or CssPendingSubstitution))
            {
                InheritedProperties.Add(ref inherited, property);
            }

            if (parentStyle?.FontDependents is { } parentDependents && ReferenceEquals(value, parentStyle.Get(property))
                && property != PropertyId.FontSize && parentDependents.Covers(property))
            {
                (inheritedDependents ??= []).Add(property);
            }

            if (parentStyle?.VarDependents is { } parentVarDependents && ReferenceEquals(value, parentStyle.Get(property))
                && parentVarDependents.Covers(property))
            {
                (inheritedVarDependents ??= []).Add(property);
            }

            values[(int)property] = value;
        }

        // An outside marker is a separate block container. An inside marker
        // participates directly in the list item's inline formatting context.
        if (restricted == PseudoProperties.Set.Marker && values[(int)PropertyId.ListStylePosition] is CssKeyword { Name: "outside" }
            && !CssDisplay.IsInlineListItem(parentStyle?.Get(PropertyId.Display)))
        {
            values[(int)PropertyId.Display] = OutsideMarkerDisplay;
        }

        if (topLayer)
        {
            if (values[(int)PropertyId.Display] is CssKeyword { Name: "contents" })
            {
                values[(int)PropertyId.Display] = new CssKeyword("block");
            }
            if (values[(int)PropertyId.Position] is not CssKeyword { Name: "absolute" or "fixed" })
            {
                values[(int)PropertyId.Position] = new CssKeyword("absolute");
            }
        }

        if (values[(int)PropertyId.JustifyItems] is CssKeyword { Name: "legacy" })
        {
            values[(int)PropertyId.JustifyItems] = LegacyJustification(parentStyle);
        }

        // Resolve logical parent alignment in the parent's writing direction.
        if (values[(int)PropertyId.TextAlignAll] is CssKeyword { Name: "match-parent" })
        {
            values[(int)PropertyId.TextAlignAll] = ParentAlignment(parentStyle, PropertyId.TextAlignAll);
        }
        if (values[(int)PropertyId.TextCombineUpright] is CssKeyword { Name: "digits" } digits)
        {
            values[(int)PropertyId.TextCombineUpright] = new CssValueList([digits, new CssNumber(2)]);
        }
        // A parent's automatic last line follows its paragraph alignment.
        // Keep match-parent until layout can use the parent's line direction.
        if (values[(int)PropertyId.TextAlignLast] is CssKeyword { Name: "match-parent" }
            && parentStyle?.Get(PropertyId.TextAlignLast) is not CssKeyword { Name: "auto" })
        {
            values[(int)PropertyId.TextAlignLast] = ParentAlignment(parentStyle, PropertyId.TextAlignLast);
        }

        // CSS Content 3 §2.5. Keep match-parent for automatic quotation marks.
        // Layout resolves the language when it visits the generating element.
        if (values[(int)PropertyId.Quotes] is CssKeyword { Name: "match-parent" }
            && parentStyle?.Get(PropertyId.Quotes) is { } quotes and not CssKeyword { Name: "auto" })
        {
            values[(int)PropertyId.Quotes] = quotes;
        }

        static CssValue ParentAlignment(ComputedStyle? parent, PropertyId property)
        {
            if (parent is null)
            {
                return PropertyRegistry.InitialValue(PropertyId.TextAlignAll);
            }
            var align = parent.Get(property);
            if (align is CssKeyword { Name: "start" or "end" } logical)
            {
                var rtl = parent.Get(PropertyId.Direction) is CssKeyword { Name: "rtl" };
                return new CssKeyword((logical.Name == "start") == rtl ? "right" : "left");
            }
            return align;
        }

        // CSS Fonts 4 §2.2: bolder and lighter compute against the parent's
        // weight, so descendants inherit a number.
        var inheritedWeight = parentStyle?.Get(PropertyId.FontWeight) is CssNumber parentWeight ? parentWeight.Value : FontWeightValue.Normal;
        if (FontWeightValue.Compute(values[(int)PropertyId.FontWeight], inheritedWeight) is { } weight)
        {
            values[(int)PropertyId.FontWeight] = new CssNumber(weight);
        }

        // CSS Content 3 §2. Normal suppresses only these generated boxes.
        if (context.PseudoElement is PseudoElement.Before or PseudoElement.After
            && values[(int)PropertyId.Content] is CssKeyword { Name: "normal" })
        {
            values[(int)PropertyId.Content] = NoGeneratedContent;
        }

        var fontSizeInherited = parentStyle is not null && ReferenceEquals(values[(int)PropertyId.FontSize], parentStyle.Get(PropertyId.FontSize));
        var lineHeightInherited = parentStyle is not null && ReferenceEquals(values[(int)PropertyId.LineHeight], parentStyle.Get(PropertyId.LineHeight));
        var fontDependents = WithFontRelativeCustomProperties(
            CollectFontDependents(values, parentStyle is null, fontSizeInherited, lineHeightInherited, inheritedDependents),
            customProperties,
            inheritedCustomProperties,
            parentStyle);
        var (rootFontPx, rootLineHeightPx, lengthContext, fontSizeContext, readsContainer) = ResolveLengths(values, parentStyle, element);
        if (scratch.Identifiers is { NeedsLengths: true, Lengths: null })
        {
            // The resulting identifier can change any property, including a
            // variable name. Compute the cascade once with the resolved units.
            return Compute(element, parentStyle, tree, context, sharing, lengthContext, fontSizeContext);
        }
        readsSiblings |= scratch.Identifiers.ReadsSiblings;
        if (!readsContainer && scratch.Identifiers.ReadsContainer)
        {
            RecordContainerRead(element, name: null);
            readsContainer = true;
        }
        if (values[(int)PropertyId.Color] is CssColorExpression colorExpression)
        {
            values[(int)PropertyId.Color] = colorExpression.Compute(lengthContext, parentStyle?.GetColor(PropertyId.Color) ?? CssColor.Black);
        }

        AdjustLegacyLineClampDisplay(values);
        var inlinifiesChildren = AdjustRubyDisplay(values, parentStyle);
        if (values[(int)PropertyId.Display] is not CssKeyword { Name: "grid-lanes" or "inline-grid-lanes" })
        {
            ResetIntrinsicRepeat(values, PropertyId.GridTemplateColumns);
            ResetIntrinsicRepeat(values, PropertyId.GridTemplateRows);

            static void ResetIntrinsicRepeat(CssValue[] values, PropertyId id)
            {
                if (values[(int)id] is not CssKeyword && PropertyRegistry.HasIntrinsicGridRepeat(values[(int)id]))
                {
                    values[(int)id] = PropertyRegistry.InitialValue(id);
                }
            }
        }

        // CSS Containment 2 §4. Automatic visibility preserves each
        // intrinsic size as a fallback until the element has been rendered.
        if (values[(int)PropertyId.ContentVisibility] is CssKeyword { Name: "auto" })
        {
            AddAutomaticSize(ref values[(int)PropertyId.ContainIntrinsicWidth]);
            AddAutomaticSize(ref values[(int)PropertyId.ContainIntrinsicHeight]);

            static void AddAutomaticSize(ref CssValue value)
            {
                if (value is not CssValueList { Values: [CssKeyword { Name: "auto" }, _] })
                {
                    value = new CssValueList([new CssKeyword("auto"), value]);
                }
            }
        }

        customProperties = CustomPropertyCascade.ComputeRegistered(
            customProperties, inheritedCustomProperties, CustomPropertyRegistrations, lengthContext, element.OwnerDocument?.BaseUrl);
        HasPositionFallbacks |= values[(int)PropertyId.PositionTryFallbacks] is CssValueList;
        var zoom = values[(int)PropertyId.Zoom] switch
        {
            CssPercentage percent => percent.Value / 100,
            CssNumber number => number.Value,
            _ => 1,
        };
        if (zoom <= 0 || !double.IsFinite(zoom))
        {
            zoom = 1;
        }
        if (values[(int)PropertyId.Zoom] is not CssNumber { Value: > 0 })
        {
            values[(int)PropertyId.Zoom] = new CssNumber(zoom);
        }
        var style = new ComputedStyle(values, customProperties, _mediaContext.Resolution)
        {
            EffectiveZoom = (parentStyle?.EffectiveZoom ?? 1) * zoom,
            ImportantPosition = importantPosition?.ToArray(),
            InlinifiesChildren = inlinifiesChildren,
            NameScopes = animationScope is null && listScope is null && contentScope is null && anchorScopes is null
                ? null : new TreeNameScopes(animationScope, listScope, contentScope, anchorScopes),
            InheritedCurrentColor = values[(int)PropertyId.Color] is CssKeyword { Name: var colorName }
                && colorName.Equals("currentcolor", StringComparison.OrdinalIgnoreCase)
                ? parentStyle?.GetColor(PropertyId.Color) : null,
            RootFontSizePx = rootFontPx,
            RootLineHeight = rootLineHeightPx,
            LengthContext = lengthContext,
            FontSizeContext = fontSizeContext,
            FontDependents = fontDependents,
            NamedAlternates = values[(int)PropertyId.FontVariantAlternates] is CssFunctionValue or CssValueList
                ? (_fontAlternates ??= new FontAlternates(ActiveDefinitions(static index => index.FontFeatures)))
                    .Resolve(values[(int)PropertyId.FontFamily], values[(int)PropertyId.FontVariantAlternates])
                : [],
            VarDependents = CollectVarDependents(varDependents, inheritedVarDependents, customWinners),
            Inherited = InheritedProperties.Of(inherited),
            Registrations = CustomPropertyRegistrations,
        };
        if (t_containerRead is { } read)
        {
            t_containerRead = null;
            ContainerSizeReads?.TryAdd(style, read);
            return style;
        }

        // Of two threads that computed equal styles, both keep the first, so
        // the children of either share with each other.
        return shareable && !readsContainer && !readsSiblings ? sharing!.AddMatched(matched.ToStored(), style) : style;
    }

    // CSS Overflow 4 §5.3: a box with a clamping continue value and a
    // vertical -webkit-box-orient computes -webkit-box / -webkit-inline-box
    // display as a block container (flow-root / inline-block).
    private static void AdjustLegacyLineClampDisplay(CssValue[] values)
    {
        if (values[(int)PropertyId.LineClamp] is not CssLineClamp
            || values[(int)PropertyId.BoxOrient] is not CssKeyword { Name: "vertical" }
            || values[(int)PropertyId.Display] is not CssKeyword display)
        {
            return;
        }

        if (display.Name == "-webkit-box")
        {
            values[(int)PropertyId.Display] = new CssKeyword("flow-root");
        }
        else if (display.Name == "-webkit-inline-box")
        {
            values[(int)PropertyId.Display] = new CssKeyword("inline-block");
        }
    }

    // CSS Display 3 §2.7, CSS Ruby 1 §§2 and 3. Ruby establishes an
    // inline-only context. A block flow box keeps its own formatting
    // context as an inline-block, which ends the constraint.
    private static bool AdjustRubyDisplay(CssValue[] values, ComputedStyle? parent)
    {
        if (values[(int)PropertyId.Display] is not CssKeyword display)
        {
            return false;
        }
        if (parent is { InlinifiesChildren: true }
            && values[(int)PropertyId.Position] is not CssKeyword { Name: "absolute" or "fixed" }
            && values[(int)PropertyId.Float] is CssKeyword { Name: "none" })
        {
            if (display.Name is "inline" or "contents")
            {
                return true;
            }
            values[(int)PropertyId.Display] = display.Name switch
            {
                "block" or "flow-root" => new CssKeyword("inline-block"),
                "list-item" or "flow-root list-item" => new CssKeyword("inline flow-root list-item"),
                "flex" => new CssKeyword("inline-flex"),
                "grid" => new CssKeyword("inline-grid"),
                "grid-lanes" => new CssKeyword("inline-grid-lanes"),
                "table" => new CssKeyword("inline-table"),
                "block ruby" => new CssKeyword("ruby"),
                _ => display,
            };
        }
        if (display.Name is not ("ruby" or "block ruby" or "ruby-base" or "ruby-text" or "ruby-base-container" or "ruby-text-container"))
        {
            return false;
        }
        ref var bidi = ref values[(int)PropertyId.UnicodeBidi];
        bidi = bidi switch
        {
            CssKeyword { Name: "normal" or "embed" } => new CssKeyword("isolate"),
            CssKeyword { Name: "bidi-override" } => new CssKeyword("isolate-override"),
            _ => bidi,
        };
        return true;
    }

    // The properties whose length has the range [0, ∞] in CSS Sizing 3,
    // CSS Box 4, CSS Flexbox 1, CSS Box Alignment 3, CSS Grid 3, CSS Scroll Snap 1 and SVG 2.
    private static readonly PropertyId[] s_nonNegativeLengths =
    [
        PropertyId.Width, PropertyId.MinWidth, PropertyId.MaxWidth, PropertyId.Height, PropertyId.MinHeight, PropertyId.MaxHeight,
        PropertyId.PaddingTop, PropertyId.PaddingRight, PropertyId.PaddingBottom, PropertyId.PaddingLeft,
        PropertyId.ScrollPaddingTop, PropertyId.ScrollPaddingRight, PropertyId.ScrollPaddingBottom, PropertyId.ScrollPaddingLeft,
        PropertyId.BorderTopWidth, PropertyId.BorderRightWidth, PropertyId.BorderBottomWidth, PropertyId.BorderLeftWidth,
        PropertyId.FlexBasis, PropertyId.RowGap, PropertyId.ColumnGap, PropertyId.FitTolerance,
        PropertyId.GridTemplateColumns, PropertyId.GridTemplateRows, PropertyId.GridAutoColumns, PropertyId.GridAutoRows,
        PropertyId.R, PropertyId.Rx, PropertyId.Ry, PropertyId.Perspective,
    ];

    // CSS Values 4 §6.1.1. A font-affecting property cannot use the
    // metrics of the face it selects. Only font-size percentages refer
    // to the parent's font size. Other percentages keep their own type.
    internal static CssResolutionContext PropertyContext(
        PropertyId property, CssResolutionContext lengths, CssResolutionContext fontSize)
        => property == PropertyId.FontSize ? fontSize
            : PropertyRegistry.Name(property).StartsWith("font-", StringComparison.Ordinal)
                ? FontSettingContext(fontSize) : lengths;

    private static CssResolutionContext FontSettingContext(CssResolutionContext fontSize)
        => fontSize.HasPercentageBasis ? fontSize with { PercentageBasisPx = double.NaN } : fontSize;

    private static readonly PropertyId[] FontSettings =
    [
        PropertyId.FontWeight, PropertyId.FontStretch, PropertyId.FontStyle, PropertyId.FontSizeAdjust,
        PropertyId.FontFeatureSettings, PropertyId.FontVariationSettings, PropertyId.FontPalette,
    ];

    /// <summary>
    /// Computed-value-time length resolution per CSS Values 4 §6. Resolves
    /// <c>em</c>/<c>rem</c>/<c>lh</c>/<c>rlh</c>/<c>cap</c>/<c>ch</c>/<c>ex</c>/<c>ic</c>,
    /// viewport units (<c>vh</c>/<c>vw</c>/<c>sv*</c>/<c>lv*</c>/<c>dv*</c>),
    /// and container units (<c>cq*</c>) to absolute pixels using
    /// <see cref="MediaContext"/> and the cascaded font-size. Reduces
    /// <see cref="CssCalc"/> trees to literals where possible. Percentages are
    /// left symbolic — they resolve at layout time against the containing block.
    /// </summary>
    /// <returns>The px values <c>rem</c> and <c>rlh</c> resolve to in this
    /// element's descendants, which are the root element's computed font size
    /// and line height, the context that resolved this element's lengths,
    /// the one that resolved its font size, and whether a value resolved
    /// against the element's query container.</returns>
    private (double RootFontPx, FontMetricLength RootLineHeight, CssResolutionContext Context, CssResolutionContext FontSizeContext, bool ReadsContainer) ResolveLengths(
        CssValue[] values,
        ComputedStyle? parentStyle,
        Element element)
    {
        var parentFontPx = parentStyle is not null
            ? ParentFontPx(parentStyle)
            : 16d;
        // CSS Values 4 §6.1.1: rem in the root's font-size uses the initial
        // font size; everywhere else it uses the root's computed font size.
        var inheritedRootFontPx = parentStyle?.RootFontSizePx ?? 16d;

        // Without a lookup every element's container is the viewport.
        var watchContainer = ContainerSizeLookup is not null || ContainerSizeReads is not null;
        var readsContainer = false;
        var container = ResolveContainerSize(element);
        var fontSize = values[(int)PropertyId.FontSize];
        if (watchContainer && CssCalcResolver.UsesContainerUnits(fontSize))
        {
            RecordContainerRead(element, name: null);
            readsContainer = true;
        }

        var horizontal = parentStyle?.LengthContext.HorizontalViewport
            ?? values[(int)PropertyId.WritingMode] is not CssKeyword { Name: not "horizontal-tb" };
        var fontSizeContext = FontSizeContext(parentStyle?.LengthContext, parentFontPx,
            inheritedRootFontPx, container, horizontal);
        var fontPx = ResolveFontSizeValue(fontSize, parentFontPx, fontSizeContext);
        values[(int)PropertyId.FontSize] = new CssLength(fontPx, CssLengthUnit.Px);

        var rootFontPx = parentStyle is null ? fontPx : inheritedRootFontPx;
        CssResolutionContext? settingsContext = null;
        foreach (var property in FontSettings)
        {
            var specified = values[(int)property];
            if (specified is not (CssCalc or CssValueList or CssFunctionValue))
            {
                continue;
            }
            if (watchContainer && !readsContainer && CssCalcResolver.UsesContainerUnits(specified))
            {
                RecordContainerRead(element, name: null);
                readsContainer = true;
            }
            var setting = CssCalcResolver.Resolve(specified, settingsContext ??= FontSettingContext(fontSizeContext));
            values[(int)property] = property == PropertyId.FontWeight && setting is CssNumber weight
                ? new CssNumber(FontAdjustment.ClampSelection(weight.Value, weight: true)) : setting;
        }
        values[(int)PropertyId.FontStretch] = ComputedFontSelection.ComputeWidth(values[(int)PropertyId.FontStretch]);
        var (ctx, lineHeightCtx) = BuildResolutionContext(fontPx, rootFontPx, fontSizeContext,
            parentStyle is null, values, container, horizontal);
        if (parentStyle is null)
        {
            // The root's other properties take rlh from its own line height.
            ctx = ctx with { RootLineHeight = ctx.LineHeight };
        }

        bool pagePrefersDark = _mediaContext.PagePrefersDark;
        var supportedSchemes = values[(int)PropertyId.ColorScheme];
        bool usesDark = supportedSchemes is CssKeyword { Name: "normal" }
            ? _mediaContext.PageUsesDark : SystemColors.UseDarkScheme(supportedSchemes, pagePrefersDark);
        if (pagePrefersDark || usesDark)
        {
            ctx = ctx with { PagePrefersDark = pagePrefersDark, DarkColorScheme = usesDark };
        }

        foreach (var property in PropertyRegistry.Ids)
        {
            if (property == PropertyId.FontSize || values[(int)property] is CssKeyword && !SystemColors.AppliesTo(property)
                || values[(int)property] is CssLength { Unit: CssLengthUnit.Px } px && double.IsFinite(px.Value))
            {
                continue;
            }

            if (watchContainer && !readsContainer && CssCalcResolver.UsesContainerUnits(values[(int)property]))
            {
                RecordContainerRead(element, name: null);
                readsContainer = true;
            }

            var resolved = CssCalcResolver.ResolveProperty(property, values[(int)property], property == PropertyId.LineHeight ? lineHeightCtx : ctx);
            // CSS Anchor Positioning §§3.2, 5.1. Only an absolutely
            // positioned box can defer its anchor queries to layout.
            if (resolved is CssAnchor or CssAnchorSize or CssCalc or CssCalcSize or CssFunctionValue
                && AnchorQueries.Contains(resolved)
                && (values[(int)PropertyId.Position] is not CssKeyword { Name: "absolute" or "fixed" }
                    || values[(int)PropertyId.Display] is CssKeyword { Name: "none" or "contents" }))
            {
                resolved = AnchorQueries.Resolve(resolved, static _ => null) ?? PropertyRegistry.InitialValue(property);
            }
            if (property is PropertyId.HyphenateLimitChars or PropertyId.HyphenateLimitLines)
            {
                resolved = CssHyphenationLimits.Compute(resolved);
            }
            else if (property == PropertyId.TextAutospaceSize && resolved is CssNumber { Value: < 0 })
            {
                resolved = new CssNumber(0);
            }
            else if (property == PropertyId.TextCombineUpright && resolved is CssValueList { Values: [var kind, CssNumber count] })
            {
                var limit = Math.Clamp(Math.Floor(count.Value + 0.5), 2, 4);
                if (limit != count.Value)
                {
                    resolved = new CssValueList([kind, new CssNumber(limit)]);
                }
            }
            else if (GridPlacement.IsLine(property))
            {
                resolved = GridPlacement.Compute(resolved);
            }
            else if (property is PropertyId.GridAutoRows or PropertyId.GridAutoColumns or PropertyId.GridTemplateRows or PropertyId.GridTemplateColumns)
            {
                resolved = GridPlacement.ComputeTracks(resolved);
            }
            values[(int)property] = CssOpacity.Compute(property, resolved);
        }

        // CSS Overflow 3 §3.1: a scrollable axis makes a visible cross axis scrollable too.
        ref var overflowX = ref values[(int)PropertyId.OverflowX];
        ref var overflowY = ref values[(int)PropertyId.OverflowY];
        if (overflowX is CssKeyword { Name: "visible" } && overflowY is CssKeyword { Name: "auto" or "scroll" or "hidden" })
        {
            overflowX = AutoOverflow;
        }
        else if (overflowY is CssKeyword { Name: "visible" } && overflowX is CssKeyword { Name: "auto" or "scroll" or "hidden" })
        {
            overflowY = AutoOverflow;
        }

        if (values[(int)PropertyId.TextSizeAdjust] is CssPercentage { Value: < 0 })
        {
            values[(int)PropertyId.TextSizeAdjust] = new CssPercentage(0);
        }

        if (values[(int)PropertyId.Perspective] is CssNumber { Value: 0 })
        {
            values[(int)PropertyId.Perspective] = CssLength.Zero;
        }

        // CSS Values 4 §10.12: the result of a math function is clamped to
        // the range of its property. A negative length parses only from a
        // math function, as the grammar of these properties rejects it.
        foreach (var property in s_nonNegativeLengths)
        {
            if (values[(int)property] is CssLength { Value: < 0 })
            {
                values[(int)property] = CssLength.Zero;
            }
        }

        if (!ReferenceEquals(parentStyle?.Get(PropertyId.FontFeatureSettings), values[(int)PropertyId.FontFeatureSettings]))
        {
            values[(int)PropertyId.FontFeatureSettings] = OpenTypeSettings.Compute(values[(int)PropertyId.FontFeatureSettings], variation: false);
        }
        if (!ReferenceEquals(parentStyle?.Get(PropertyId.FontVariationSettings), values[(int)PropertyId.FontVariationSettings]))
        {
            values[(int)PropertyId.FontVariationSettings] = OpenTypeSettings.Compute(values[(int)PropertyId.FontVariationSettings], variation: true);
        }

        values[(int)PropertyId.TextEmphasisStyle] = CssTextDecoration.ComputeEmphasis(
            values[(int)PropertyId.TextEmphasisStyle], values[(int)PropertyId.WritingMode]);

        ComputeTransforms(values);
        return (rootFontPx, ctx.RootLineHeight, ctx, fontSizeContext, readsContainer);
    }

    /// <summary>
    /// The specified values, before length resolution, that a frame's font
    /// resolves again; null when nothing in the element depends on the font.
    /// </summary>
    private static FontDependents? CollectFontDependents(
        CssValue[] values, bool isRoot, bool fontSizeInherited, bool lineHeightInherited, List<PropertyId>? inherited)
    {
        // The root's own rem and rlh in font-size and line-height name the
        // initial values, and elsewhere its own, so the root follows no root.
        bool UsesRoot(CssValue value) => !isRoot && CssCalcResolver.UsesRootFontUnits(value);
        var usesRoot = false;
        var fontSize = values[(int)PropertyId.FontSize];
        CssValue? fontSizeDependent = isRoot ? null
            : fontSizeInherited ? FontDependents.InheritedFontSize.FontSize
            : fontSize is CssPercentage or CssKeyword { Name: "larger" or "smaller" } || CssCalcResolver.UsesFontRelativeUnits(fontSize) || UsesRoot(fontSize) ? fontSize
            : null;
        usesRoot |= fontSizeDependent is not null && UsesRoot(fontSizeDependent);

        var lineHeight = values[(int)PropertyId.LineHeight];
        var lineHeightDependent = !lineHeightInherited && (lineHeight is CssPercentage || CssCalcResolver.UsesFontRelativeUnits(lineHeight) || UsesRoot(lineHeight))
            ? lineHeight
            : null;
        usesRoot |= lineHeightDependent is not null && UsesRoot(lineHeightDependent);

        List<KeyValuePair<PropertyId, CssValue>>? lengths = null;
        foreach (var property in PropertyRegistry.Ids)
        {
            if (property is PropertyId.FontSize or PropertyId.LineHeight)
            {
                continue;
            }

            var value = values[(int)property];
            if (value is CssKeyword or CssLength { Unit: CssLengthUnit.Px })
            {
                continue;
            }

            var root = CssCalcResolver.UsesRootFontUnits(value);
            if (root || CssCalcResolver.UsesFontRelativeUnits(value))
            {
                (lengths ??= []).Add(new(property, value));
                usesRoot |= root;
            }
        }

        if (lineHeightDependent is null && lengths is null && inherited is null)
        {
            return fontSizeDependent is null ? null
                : ReferenceEquals(fontSizeDependent, FontDependents.InheritedFontSize.FontSize) ? FontDependents.InheritedFontSize
                : new FontDependents(fontSizeDependent, null, [], [], usesRoot);
        }

        return new FontDependents(fontSizeDependent, lineHeightDependent, (IReadOnlyList<KeyValuePair<PropertyId, CssValue>>?)lengths ?? [], (IReadOnlyList<PropertyId>?)inherited ?? [], usesRoot);
    }

    // Registered custom properties compute their font-relative lengths
    // against the element's font, so an animated font changes them too.
    private FontDependents? WithFontRelativeCustomProperties(
        FontDependents? dependents,
        IReadOnlyDictionary<string, IReadOnlyList<CssComponentValue>> specified,
        IReadOnlyDictionary<string, IReadOnlyList<CssComponentValue>> inherited,
        ComputedStyle? parentStyle)
    {
        List<KeyValuePair<string, IReadOnlyList<CssComponentValue>>>? lengths = null;
        List<string>? inheritedNames = null;
        var usesRoot = false;
        foreach (var (name, registration) in CustomPropertyRegistrations)
        {
            if (registration.Syntax.IsUniversal
                || !specified.TryGetValue(name, out var value)
                || ReferenceEquals(value, registration.InitialValue))
            {
                continue;
            }

            if (inherited.TryGetValue(name, out var parentValue) && ReferenceEquals(value, parentValue))
            {
                if (parentStyle?.FontDependents?.CoversCustom(name) == true)
                {
                    (inheritedNames ??= []).Add(name);
                }
            }
            else if (FontDependents.UseFontUnits(value, out var root))
            {
                (lengths ??= []).Add(new(name, value));
                usesRoot |= root;
            }
        }

        if (lengths is null && inheritedNames is null)
        {
            return dependents;
        }

        return new FontDependents(
            dependents?.FontSize,
            dependents?.LineHeight,
            dependents?.Lengths ?? [],
            dependents?.Inherited ?? [],
            (dependents?.UsesRootUnits ?? false) || usesRoot)
        {
            CustomLengths = (IReadOnlyList<KeyValuePair<string, IReadOnlyList<CssComponentValue>>>?)lengths ?? [],
            InheritedCustom = (IReadOnlyList<string>?)inheritedNames ?? [],
        };
    }

    private static readonly PropertyId[] TransformListProperties =
        [PropertyId.Transform, PropertyId.Translate, PropertyId.Scale, PropertyId.Rotate];

    // CSS Transforms 2: the transform properties compute to typed lists with
    // absolute lengths. A value that substitution made invalid computes to the
    // initial value, as an invalid-at-computed-value-time declaration does.
    private static void ComputeTransforms(CssValue[] values)
    {
        foreach (var property in TransformListProperties)
        {
            if (values[(int)property] is { } value)
            {
                values[(int)property] = TransformParser.ToComputedValue(property, value)
                    ?? PropertyRegistry.InitialValue(property);
            }
        }
    }

    /// <summary>
    /// The context for the element's lengths, whose <c>lh</c> is the
    /// element's own line height, and the context for <c>line-height</c>
    /// itself, whose <c>lh</c> is the parent's.
    /// </summary>
    private (CssResolutionContext Lengths, CssResolutionContext LineHeight) BuildResolutionContext(
        double fontPx, double rootFontPx, CssResolutionContext fontSizeContext, bool isRoot,
        CssValue[] values, (double Width, double Height) container, bool horizontal)
    {
        var family = ExtractFontFamily(values);
        var selection = ComputedFontSelection.From(
            values[(int)PropertyId.FontWeight], values[(int)PropertyId.FontStretch], values[(int)PropertyId.FontStyle]);
        var opticalSize = ExtractOpticalSize(values, fontPx);
        var deferred = StackMetrics(fontPx)
            ?? (FontMetrics as IDeferredFontMetricsProvider)?.ResolveDeferred(family, fontPx, selection, opticalSize);
        var measured = deferred is null ? FontMetrics.Resolve(family, fontPx, selection, opticalSize) : null;
        var lineHeightCtx = CssResolutionContext.Default with
        {
            RootIsHorizontal = horizontal,
            FontSizePx = fontPx,
            RootFontSizePx = rootFontPx,
            LineHeight = fontSizeContext.LineHeight,
            RootLineHeight = fontSizeContext.RootLineHeight,
            RootMetrics = fontSizeContext.RootMetrics,
            UnadjustedMetrics = measured,
            XHeight = new FontMetricLength(measured, deferred, CssLengthUnit.Ex),
            CapHeight = new FontMetricLength(measured, deferred, CssLengthUnit.Cap),
            ZeroAdvance = new FontMetricLength(measured, deferred, CssLengthUnit.Ch),
            IcAdvance = new FontMetricLength(measured, deferred, CssLengthUnit.Ic),
            ViewportWidthPx = _mediaContext.ViewportWidthPx,
            ViewportHeightPx = _mediaContext.ViewportHeightPx,
            SmallViewportWidthPx = _mediaContext.ViewportWidthPx,
            SmallViewportHeightPx = _mediaContext.ViewportHeightPx,
            LargeViewportWidthPx = _mediaContext.ViewportWidthPx,
            LargeViewportHeightPx = _mediaContext.ViewportHeightPx,
            DynamicViewportWidthPx = _mediaContext.ViewportWidthPx,
            DynamicViewportHeightPx = _mediaContext.ViewportHeightPx,
            ContainerWidthPx = container.Width,
            ContainerHeightPx = container.Height,
        };

        var adjustment = values[(int)PropertyId.FontSizeAdjust];
        if (adjustment is not CssKeyword { Name: "none" })
        {
            var specified = CssCalcResolver.Resolve(adjustment, lineHeightCtx);
            var sampleSize = fontPx > 0 ? fontPx : 100;
            var metrics = fontPx > 0 ? measured ?? deferred!.Value : Measure(sampleSize);
            var (computed, scale) = FontAdjustment.Compute(specified, sampleSize, metrics);
            values[(int)PropertyId.FontSizeAdjust] = computed;
            if (scale != 1 && fontPx * scale <= float.MaxValue)
            {
                var used = fontPx * scale;
                measured = used > 0 ? Measure(used) : new FontMetrics(0, 0, 0, 0, 0);
                deferred = null;
                lineHeightCtx = lineHeightCtx with
                {
                    FontSizeScale = scale,
                    UnadjustedMetrics = metrics,
                    MetricSizePx = sampleSize,
                    XHeightPx = measured.XHeightPx,
                    CapHeightPx = measured.CapHeightPx,
                    ZeroAdvancePx = measured.ZeroAdvancePx,
                    IcAdvancePx = measured.IcAdvancePx,
                };
            }
        }

        if (values[(int)PropertyId.WritingMode] is CssKeyword { Name: "vertical-rl" or "vertical-lr" }
            && values[(int)PropertyId.TextOrientation] is CssKeyword { Name: "upright" })
        {
            // Upright digits occupy one em along the inline axis.
            lineHeightCtx = lineHeightCtx with { ZeroAdvancePx = fontPx * lineHeightCtx.FontSizeScale };
        }

        if (isRoot)
        {
            // The root's descendants use the adjusted glyph metrics, even if
            // their own font stack and size are completely different.
            lineHeightCtx = lineHeightCtx with { RootMetrics = new RootFontMetrics(lineHeightCtx) };
        }
        var lineHeight = ResolveLineHeight(values[(int)PropertyId.LineHeight], fontPx, new FontMetricLength(measured, deferred, CssLengthUnit.Lh), lineHeightCtx);
        return (lineHeightCtx with { LineHeight = lineHeight }, lineHeightCtx);

        Lazy<FontMetrics>? StackMetrics(double size) => (FontMetrics as IFontStackMetricsProvider)?.ResolveDeferred(
            values[(int)PropertyId.FontFamily], size, selection,
            values[(int)PropertyId.FontOpticalSizing] is not CssKeyword { Name: "none" },
            values[(int)PropertyId.FontVariationSettings]);

        FontMetrics Measure(double size) => StackMetrics(size)?.Value ?? FontMetrics.Resolve(family, size, selection, opticalSize);
    }

    /// <summary>
    /// CSS Inline 3 §4.2: the line height in px that <c>lh</c> names. A
    /// number or percentage scales the font size, and <c>normal</c> uses the
    /// font's metrics as layout does.
    /// </summary>
    internal static double LineHeightPx(CssValue? lineHeight, double fontPx, double normalPx, CssResolutionContext ctx)
        => ResolveLineHeight(lineHeight, fontPx, new FontMetricLength(normalPx), ctx).Value;

    private static FontMetricLength ResolveLineHeight(CssValue? lineHeight, double fontPx, FontMetricLength normal, CssResolutionContext ctx)
    {
        var resolved = lineHeight is null or CssKeyword ? lineHeight : CssCalcResolver.Resolve(lineHeight, ctx with { PercentageBasisPx = fontPx });
        return resolved switch
        {
            CssLength { Unit: CssLengthUnit.Px } length => new(length.Value),
            CssNumber number => new(number.Value * fontPx),
            CssPercentage percentage => new(percentage.Value / 100 * fontPx),
            _ => normal,
        };
    }

    private (double Width, double Height) ResolveContainerSize(Element element)
    {
        // CSS Containment 3 §5.1: an axis with no eligible query container uses
        // the small viewport.
        var (width, height) = FindContainerSize(element, name: null);
        return (width ?? _mediaContext.ViewportWidthPx, height ?? _mediaContext.ViewportHeightPx);
    }

    private (double? Width, double? Height) FindContainerSize(Element element, string? name)
    {
        double? width = null;
        double? height = null;
        if (ContainerSizeLookup is { } lookup)
        {
            // CSS Conditional 5 §5: query containers are flat tree ancestors.
            for (var anc = FlatTree.InheritanceParent(element);
                 anc is not null && (width is null || height is null);
                 anc = FlatTree.InheritanceParent(anc))
            {
                if (lookup(anc) is not { } container)
                {
                    continue;
                }

                // CSS Containment 3 §3.2: a named query selects the nearest
                // container with that name; names are case-sensitive.
                if (name is not null)
                {
                    if (container.Names.Contains(name, StringComparer.Ordinal))
                    {
                        return (container.QueryWidth, container.Height);
                    }

                    continue;
                }

                width ??= container.QueryWidth;
                height ??= container.Height;
            }
        }

        return (width, height);
    }

    private void RecordContainerRead(Element element, string? name)
    {
        var (width, height) = FindContainerSize(element, name);
        TrackContainerRead(element, new ContainerRead(name, width, height));
    }

    private void TrackContainerRead(Element element, ContainerRead read)
    {
        if (ContainerSizeReads is not null)
        {
            t_containerRead ??= (element, []);
            if (!t_containerRead.Value.Reads.Contains(read))
            {
                t_containerRead.Value.Reads.Add(read);
            }
        }
    }

    private bool ContainerQueryMatches(RuleCondition condition, Element element, SelectorMatchContext? matching, CascadeCache? cache)
    {
        foreach (var query in condition.ContainerQueries)
        {
            if (query.QueriesStyle)
            {
                cache?.NoteStyleQuery(element);
            }

            var (read, container, style) = ReadQueryContainer(element, matching?.PseudoElement is not null, query, matching, cache);
            if (query.QueriesSize)
            {
                TrackContainerRead(element, read);
            }

            if (container is not null)
            {
                var size = read.Width is not null || read.Height is not null ? _mediaContext with
                {
                    ViewportWidthPx = read.Width ?? 0,
                    ViewportHeightPx = read.Height ?? 0,
                    VerticalContainer = read.IsVertical,
                } : null;
                if (query.Matches(size, style, container, read.UnitBasis))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private (ContainerRead Read, Element? Container, ComputedStyle? Style) ReadQueryContainer(
        Element element, bool forPseudoElement, ContainerQueryCondition query, SelectorMatchContext? matching, CascadeCache? cache)
    {
        var read = new ContainerRead(query.Name, null, null) { Query = query, ForPseudoElement = forPseudoElement };
        if (!query.QueriesStyle && ContainerSizeLookup is null)
        {
            return (read, null, null);
        }

        var start = forPseudoElement ? element : FlatTree.InheritanceParent(element);
        for (var parent = start; parent is not null; parent = FlatTree.InheritanceParent(parent))
        {
            var size = ContainerSizeLookup?.Invoke(parent);
            ComputedStyle? style = null;
            // A boxless ancestor can still select the query. Its size is
            // unknown, so an outer box must not supply the missing dimensions.
            if (query.QueriesStyle || size is null)
            {
                cache ??= new CascadeCache();
                if (!cache.TryGet(parent, out style))
                {
                    var previousRead = t_containerRead;
                    try
                    {
                        style = ComputeWithAncestors(parent, matching?.ForOriginatingElement(), cache);
                    }
                    finally
                    {
                        t_containerRead = previousRead;
                    }
                }
            }

            var eligible = size ?? (query.QueriesSize && style is not null ? QueryContainer.FromContentBox(style, 0, 0) : null);
            if (!query.CanQuery(eligible) || (query.QueriesScroll && !QueryContainer.HasType(style!, "scroll-state")))
            {
                continue;
            }

            if (query.Name is { } name && !(style is not null ? QueryContainer.NamesOf(style) : size!.Names).Contains(name, StringComparer.Ordinal))
            {
                continue;
            }

            return (read with
            {
                Width = size?.QueryWidth,
                Height = size?.Height,
                IsVertical = size?.IsVertical == true,
                UnitBasis = query.ReadsUnitBasis ? ResolveContainerSize(parent) : null,
            }, parent, style);
        }

        return (read, null, null);
    }

    private static string ExtractFontFamily(CssValue[] values)
        => values[(int)PropertyId.FontFamily] switch
        {
            CssKeyword k => k.Name,
            CssString s => s.Value,
            CssValueList list when list.Values.Count > 0 => list.Values[0] switch
            {
                CssKeyword k => k.Name,
                CssString s => s.Value,
                _ => "serif",
            },
            _ => "serif",
        };

    // CSS Fonts 4 §7.9: font-optical-sizing: auto sets opsz to the font size;
    // an opsz in font-variation-settings wins. Mirrors FontSpec.FromStyle.
    private static double? ExtractOpticalSize(CssValue[] values, double fontPx)
    {
        if (values[(int)PropertyId.FontVariationSettings] is CssValueList settings)
        {
            for (var i = settings.Values.Count - 2; i >= 0; i--)
            {
                if (settings.Values[i] is CssString { Value: "opsz" } && settings.Values[i + 1] is CssNumber opsz)
                {
                    return opsz.Value;
                }
            }
        }

        return values[(int)PropertyId.FontOpticalSizing] is CssKeyword { Name: "none" } ? null : fontPx;
    }

    private static double ParentFontPx(ComputedStyle parentStyle)
    {
        var v = parentStyle.Get(PropertyId.FontSize);
        return v is CssLength { Unit: CssLengthUnit.Px } len ? len.Value : 16d;
    }

    // CSS Containment 3 §5.1: cq* units in font-size resolve against the
    // element's query container, like every other property.
    private CssResolutionContext FontSizeContext(CssResolutionContext? parent, double parentFontPx, double rootFontPx,
        (double Width, double Height) container, bool? rootHorizontal = null)
    {
        // A root font-affecting property resolves lengths against the
        // initial font, including its measured normal line height.
        var initial = parent is null ? InitialFontMetrics(FontMetrics) : null;
        var lineHeight = parent?.LineHeight ?? new FontMetricLength(null, initial, CssLengthUnit.Lh);
        var context = CssResolutionContext.Default with
        {
            RootIsHorizontal = rootHorizontal ?? parent?.HorizontalViewport,
            FontSizePx = parentFontPx,
            RootFontSizePx = rootFontPx,
            LineHeight = lineHeight,
            RootLineHeight = parent?.RootLineHeight ?? lineHeight,
            RootMetrics = parent?.RootMetrics,
            XHeight = parent?.XHeight ?? new FontMetricLength(null, initial, CssLengthUnit.Ex),
            CapHeight = parent?.CapHeight ?? new FontMetricLength(null, initial, CssLengthUnit.Cap),
            ZeroAdvance = parent?.ZeroAdvance ?? new FontMetricLength(null, initial, CssLengthUnit.Ch),
            IcAdvance = parent?.IcAdvance ?? new FontMetricLength(null, initial, CssLengthUnit.Ic),
            ViewportWidthPx = _mediaContext.ViewportWidthPx,
            ViewportHeightPx = _mediaContext.ViewportHeightPx,
            SmallViewportWidthPx = _mediaContext.ViewportWidthPx,
            SmallViewportHeightPx = _mediaContext.ViewportHeightPx,
            LargeViewportWidthPx = _mediaContext.ViewportWidthPx,
            LargeViewportHeightPx = _mediaContext.ViewportHeightPx,
            DynamicViewportWidthPx = _mediaContext.ViewportWidthPx,
            DynamicViewportHeightPx = _mediaContext.ViewportHeightPx,
            ContainerWidthPx = container.Width,
            ContainerHeightPx = container.Height,
            PercentageBasisPx = parentFontPx,
        };
        return parent is null ? context with { RootMetrics = new RootFontMetrics(context) } : context;
    }

    private static Lazy<FontMetrics> InitialFontMetrics(IFontMetricsProvider provider)
    {
        var family = ((CssKeyword)PropertyRegistry.InitialValue(PropertyId.FontFamily)).Name;
        var size = CssResolutionContext.Default.FontSizePx;
        var selection = Starling.Common.Text.FontSelection.Default;
        return provider is IDeferredFontMetricsProvider deferred
            ? deferred.ResolveDeferred(family, size, selection, size)
            : new Lazy<FontMetrics>(() => provider.Resolve(family, size, selection, size));
    }

    internal static double ResolveFontSizeValue(CssValue value, double parentFontPx, CssResolutionContext ctx)
    {
        var resolved = CssCalcResolver.Resolve(value, ctx);
        return resolved switch
        {
            CssLength { Unit: CssLengthUnit.Px } len => len.Value,
            CssNumber n => n.Value,
            CssKeyword keyword => FontSizeKeywordPx(keyword.Name, parentFontPx),
            _ => parentFontPx,
        };
    }

    // CSS Fonts 4 §2.5: Chrome's absolute-size table at a 16px medium, and a
    // 1.2 step for the relative keywords.
    private static double FontSizeKeywordPx(string keyword, double parentFontPx) => keyword switch
    {
        "xx-small" => 9,
        "x-small" => 10,
        "small" => 13,
        "medium" => 16,
        "large" => 18,
        "x-large" => 24,
        "xx-large" => 32,
        "xxx-large" => 48,
        "smaller" => parentFontPx / 1.2,
        "larger" => parentFontPx * 1.2,
        _ => parentFontPx,
    };

    private static string Combine(string? parent, string child)
        => string.IsNullOrEmpty(parent) ? child : parent + "." + child;

    private static bool HasBaseAppearance(ComputedStyle style)
        => style.Get(PropertyId.Appearance) is CssKeyword { Name: "base" or "base-select" };

    private StyleSheet? ContextStyleSheet(
        Element element, ComputedStyle? parent, SelectorMatchContext context, CascadeCache? cache)
    {
        if (element.Namespace == Element.HtmlNamespace && context.PseudoElement is null)
        {
            if (element.LocalName == "form" && element.OwnerDocument?.IsHtml == true
                || element.LocalName == "th" && element.ParentNode is not null
                && parent?.Get(PropertyId.TextAlignAll) is CssKeyword { Name: "start" })
            {
                return s_tableContextSheet;
            }
        }

        return HtmlFormControls.SelectOf(element) is { } select
            ? OptionStyleSheet(select, element, parent, context, cache) : null;
    }

    private StyleSheet? OptionStyleSheet(
        Element select, Element option, ComputedStyle? parent, SelectorMatchContext context, CascadeCache? cache)
    {
        var owner = context.PseudoElement is null && parent is not null && select == option.ParentElement
            ? parent
            : ComputeWithAncestors(select, context.ForOriginatingElement(), cache);
        return HasBaseAppearance(owner)
            ? s_baseOptionSheet
            : HtmlFormControls.IsListBox(select) ? s_listOptionSheet : null;
    }

    private void GatherFromIndexedRules(
        SheetIndex sheetIndex,
        StyleOrigin origin,
        Element element,
        SelectorMatchContext? context,
        MatchedStyleKey matched,
        LayerOrder layerOrder,
        int contextRank,
        List<SelectorIndexEntry<IndexedStyleRule>> selectorScratch,
        HashSet<int> selectorScratchSeen,
        CascadeCache? cache,
        IReadOnlyCollection<string>? ownParts = null)
    {
        sheetIndex.Selectors.GetCandidates(
            element,
            selectorScratch,
            selectorScratchSeen,
            filterPseudoElement: true,
            pseudoElement: context?.PseudoOrigin ?? context?.PseudoElement);

        // :host::part() is in the same encapsulation context as ordinary
        // rules of this sheet. Interleave the candidates in source order.
        if (ownParts is { Count: > 0 } && sheetIndex.Dependencies.UsesParts && context?.ShadowHost is { } host)
        {
            var extra = MatchScratch.Rent();
            try
            {
                sheetIndex.Selectors.GetCandidates(host, extra.Entries, extra.Seen, filterPseudoElement: true, PseudoElement.Part);
                if (extra.Entries.Count > 0)
                {
                    selectorScratch.AddRange(extra.Entries);
                    selectorScratch.Sort(static (a, b) => a.Sequence.CompareTo(b.Sequence));
                }
            }
            finally
            {
                MatchScratch.Return(extra);
            }
        }

        IndexedStyleRule? currentRule = null;
        bool currentConditionsMatched = false;
        int currentLayerIndex = LayerOrder.UnlayeredIndex;

        foreach (var entry in selectorScratch)
        {
            var indexedRule = entry.Value;
            if (!ReferenceEquals(indexedRule, currentRule))
            {
                currentRule = indexedRule;
                currentConditionsMatched = ConditionsMatch(indexedRule.Conditions, element, context, cache);
                currentLayerIndex = currentConditionsMatched
                    ? layerOrder.GetIndex(indexedRule.LayerPath)
                    : LayerOrder.UnlayeredIndex;
            }

            if (!currentConditionsMatched)
            {
                continue;
            }

            var distance = entry.PseudoElementTarget == PseudoElement.Part && ownParts is not null && context?.ShadowHost is { } originating
                ? ScopeProximity(indexedRule.Scope, entry.Selector, originating, context, element, ownParts)
                : ScopeProximity(indexedRule.Scope, entry.Selector, element, context ?? SelectorMatchContext.Default);
            if (distance is not { } proximity)
            {
                continue;
            }

            matched.Add(
                indexedRule.ReadsAttributes && entry.PseudoElementTarget == PseudoElement.Part && context?.ShadowHost is { } owner
                    ? ArbitrarySubstitution.WithAttributeOrigin(indexedRule.Rule.Declarations, owner)
                    : indexedRule.Rule.Declarations,
                origin,
                sheetIndex.SpecificityOf(entry),
                currentLayerIndex,
                indexedRule.LayerPath,
                contextRank,
                proximity,
                indexedRule.ReadsAttributes);
        }
    }

    private void GatherProjectedRules(
        Element element,
        ShadowRoot? tree,
        SelectorMatchContext context,
        MatchedStyleKey matched,
        List<SelectorIndexEntry<IndexedStyleRule>> selectorScratch,
        HashSet<int> selectorScratchSeen,
        CascadeCache? cache,
        bool includeOwnParts)
    {
        if (Dependencies.UsesSlotted)
        {
            GatherSlotted(element, context, matched, selectorScratch, selectorScratchSeen, cache);
        }
        if (tree is not null && Dependencies.UsesParts && element.GetAttribute("part") is { } part)
        {
            GatherParts(element, tree, part, context, matched, selectorScratch, selectorScratchSeen, cache, includeOwnParts);
        }
    }

    // CSS Shadow 1 §3.2.4: the ::slotted() rules of each shadow tree whose
    // slot the element is assigned to, after flattening. A deeper slot's tree
    // comes later in shadow-including tree order, so it is further in.
    private void GatherSlotted(
        Element element,
        SelectorMatchContext context,
        MatchedStyleKey matched,
        List<SelectorIndexEntry<IndexedStyleRule>> selectorScratch,
        HashSet<int> selectorScratchSeen,
        CascadeCache? cache)
    {
        if (FlatTree.IsSlotElement(element) && element.IsInShadowTree)
        {
            return;
        }

        var rank = OwnTreeContextRank;
        for (var slot = FlattenedAssignment(element); slot is not null; slot = FlattenedAssignment(slot))
        {
            rank++;
            if (slot.GetRootNode(default) is ShadowRoot root && _shadowScopes.TryGetValue(root, out var scope))
            {
                GatherShadowPseudoElement(
                    scope.Sheets, scope.Layers, slot, element, partNames: null, context.WithShadowHost(root.Host), matched, rank,
                    selectorScratch, selectorScratchSeen, cache);
            }
        }
    }

    // A slot's fallback is not assigned to that slot. It can still be
    // assigned through a second slot when the first slot is flattened.
    private static Element? FlattenedAssignment(Element element)
    {
        while (true)
        {
            if (ShadowIncluding.AssignedSlot(element) is { } assigned)
            {
                return assigned;
            }
            if (element.ParentNode is not Element parent || !FlatTree.IsSlotElement(parent)
                || parent.GetRootNode(default) is not ShadowRoot root || root.AssignedNodes(parent).Count != 0)
            {
                return null;
            }
            element = parent;
        }
    }

    // CSS Shadow 1 §5.4: the ::part() rules that reach the element through its
    // part attribute and the exportparts of each host around it. The tree
    // that holds a host comes before the host's shadow tree, so it is further out.
    private void GatherParts(
        Element element,
        ShadowRoot tree,
        string part,
        SelectorMatchContext context,
        MatchedStyleKey matched,
        List<SelectorIndexEntry<IndexedStyleRule>> selectorScratch,
        HashSet<int> selectorScratchSeen,
        CascadeCache? cache,
        bool includeOwnParts)
    {
        var names = PartNames.Parse(part);
        var rank = OwnTreeContextRank;
        for (var root = tree; names.Count > 0;)
        {
            var host = root.Host;
            if ((includeOwnParts || !ReferenceEquals(root, tree)) && _shadowScopes.TryGetValue(root, out var inner))
            {
                GatherShadowPseudoElement(
                    inner.Sheets, inner.Layers, host, element, names, context.WithShadowHost(host), matched, rank,
                    selectorScratch, selectorScratchSeen, cache);
            }

            rank--;
            if (host.GetRootNode(default) is not ShadowRoot outer)
            {
                GatherShadowPseudoElement(
                    _documentSheets, layers: null, host, element, names, context.WithShadowHost(null), matched, rank,
                    selectorScratch, selectorScratchSeen, cache);
                return;
            }

            if (_shadowScopes.TryGetValue(outer, out var outerScope))
            {
                GatherShadowPseudoElement(
                    outerScope.Sheets, outerScope.Layers, host, element, names, context.WithShadowHost(outer.Host), matched, rank,
                    selectorScratch, selectorScratchSeen, cache);
            }

            names = PartNames.Export(host.GetAttribute("exportparts"), names);
            root = outer;
        }
    }

    private void GatherShadowPseudoElement(
        List<StyleSheet> sheets,
        LayerOrder? layers,
        Element originating,
        Element subject,
        IReadOnlyCollection<string>? partNames,
        SelectorMatchContext context,
        MatchedStyleKey matched,
        int contextRank,
        List<SelectorIndexEntry<IndexedStyleRule>> selectorScratch,
        HashSet<int> selectorScratchSeen,
        CascadeCache? cache)
    {
        var pseudo = partNames is null ? PseudoElement.Slotted : PseudoElement.Part;
        foreach (var sheet in sheets)
        {
            if (!_sheetIndexes.TryGetValue(sheet, out var sheetIndex))
            {
                continue;
            }

            var layerOrder = layers ?? _layerOrders[sheet.Origin];
            sheetIndex.Selectors.GetCandidates(originating, selectorScratch, selectorScratchSeen, filterPseudoElement: true, pseudo);
            foreach (var entry in selectorScratch)
            {
                var rule = entry.Value;
                if (!ConditionsMatch(rule.Conditions, subject, context, cache)
                    || ScopeProximity(rule.Scope, entry.Selector, originating, context, subject, partNames) is not { } proximity)
                {
                    continue;
                }

                matched.Add(
                    rule.ReadsAttributes && pseudo == PseudoElement.Part
                        ? ArbitrarySubstitution.WithAttributeOrigin(rule.Rule.Declarations, originating)
                        : rule.Rule.Declarations,
                    sheet.Origin,
                    sheetIndex.SpecificityOf(entry),
                    layerOrder.GetIndex(rule.LayerPath),
                    rule.LayerPath,
                    contextRank,
                    proximity,
                    rule.ReadsAttributes);
            }
        }
    }

    /// <summary>CSS Cascade 6 §2.5: the number of generations from
    /// <paramref name="element"/> up to the nearest scoping root of
    /// <paramref name="scope"/> from which <paramref name="selector"/> matches
    /// it, <see cref="UnscopedProximity"/> for an unscoped rule, or null when
    /// the selector does not match.</summary>
    private static int? ScopeProximity(ScopeCondition? scope, ComplexSelector selector, Element element, SelectorMatchContext context,
        Element? projected = null, IReadOnlyCollection<string>? partNames = null)
    {
        bool Matches(SelectorMatchContext matching) => projected is null
            ? SelectorMatcher.Matches(selector, element, matching)
            : SelectorMatcher.MatchesShadowPseudoElement(selector, element, projected, partNames, matching);

        if (scope is null)
        {
            return Matches(context) ? UnscopedProximity : null;
        }

        var roots = context.PseudoElement is null ? context : context.ForOriginatingElement();
        var search = new ScopeCondition.RootSearch(scope, element, roots);
        var proximity = 0;
        for (Node? root = element; root is not null; root = search.ParentOf(root), proximity++)
        {
            if (search.IsActive(root) && Matches(context.WithScope(root)))
            {
                return proximity;
            }
        }

        return null;
    }

    private bool ConditionsMatch(IReadOnlyList<RuleCondition> conditions, Element? element, SelectorMatchContext? matching = null, CascadeCache? cache = null)
    {
        foreach (var condition in conditions)
        {
            switch (condition.Kind)
            {
                case RuleConditionKind.Media:
                    if (condition.QueryList is null ||
                        !_mediaMatches.GetOrAdd(
                            condition.QueryList,
                            static (list, media) => MediaQueryEvaluator.Evaluate(list, media),
                            _mediaContext))
                    {
                        return false;
                    }

                    break;
                case RuleConditionKind.Supports:
                    if (!condition.SupportsResult)
                    {
                        return false;
                    }

                    break;
                case RuleConditionKind.Container:
                    if (element is not null && !ContainerQueryMatches(condition, element, matching, cache))
                    {
                        return false;
                    }

                    break;
            }
        }

        return true;
    }

    /// <summary>
    /// SVG 2 §6.6: a presentation attribute is an author-level declaration with
    /// zero specificity that every author style sheet overrides. A value that
    /// is not one valid declaration of the attribute's property is ignored.
    /// </summary>
    private static void AddPresentationAttributes(
        Element element,
        Dictionary<PropertyId, List<CascadedValue>> candidates,
        Dictionary<string, List<CustomPropertyValue>> customCandidates,
        ref int order)
    {
        foreach (var name in s_svgPresentationAttributes)
        {
            if (element.GetAttribute(name) is { } attribute)
            {
                Add(name, attribute, ref order);
            }
        }

        foreach (var (name, id) in SvgGeometryProperties(element))
        {
            if (element.GetAttribute(name) is not { } attribute)
            {
                continue;
            }

            if (id == PropertyId.D)
            {
                AddGeometry(id, CssPathData.ParseSvg(attribute), order++);
                continue;
            }

            // SVG 2 §6.6: a bare number is a length in user units. Avoid tokenizing
            // a synthetic CSS declaration for every coordinate of every shape.
            var text = attribute.AsSpan().Trim(" \t\r\n");
            var index = 0;
            if (!Dom.Svg.SvgValueParser.TryReadNumber(text, ref index, out var number) || index != text.Length)
            {
                Add(name, attribute, ref order);
                continue;
            }

            if (!float.IsFinite((float)number)
                || (number < 0 && id is PropertyId.R or PropertyId.Rx or PropertyId.Ry or PropertyId.Width or PropertyId.Height))
            {
                continue;
            }

            AddGeometry(id, number == 0 ? CssLength.Zero : new CssLength(number, CssLengthUnit.Px), order++);
        }

        void AddGeometry(PropertyId id, CssValue value, int declarationOrder)
        {
            AddCandidate(candidates, id, new CascadedValue(value, false, StyleOrigin.Author, false, default, declarationOrder, PresentationAttributeLayerIndex)
            {
                RuleOrder = declarationOrder,
                ContextRank = OwnTreeContextRank,
                ScopeProximity = UnscopedProximity,
            });
        }

        void Add(string name, string attribute, ref int declarationOrder)
        {
            if ((name == "transform" ? TransformAttributeAsCss(attribute) : attribute) is not { } value)
            {
                return;
            }

            if (name == "font-size" && Dom.Svg.SvgValueParser.TryParseNumber(value, out _))
            {
                value = value.TrimEnd() + "px";
            }

            var declarations = new CssParser(string.Concat(name, ":", value)).ParseDeclarationList();
            if (declarations is not [{ Important: false } declaration] || !declaration.Name.Equals(name, StringComparison.Ordinal))
            {
                return;
            }

            AddDeclarations(
                element,
                declarations,
                StyleOrigin.Author,
                inline: false,
                new Specificity(0, 0, 0),
                candidates,
                customCandidates,
                ref declarationOrder,
                layerIndex: PresentationAttributeLayerIndex,
                layerPath: null,
                OwnTreeContextRank,
                UnscopedProximity);
        }
    }

    /// <summary>
    /// CSS Transforms 1 §7.1: the <c>transform</c> attribute keeps the SVG
    /// transform-list grammar, so its functions map to CSS <c>matrix()</c>
    /// functions. Null when the attribute is in error.
    /// </summary>
    private static string? TransformAttributeAsCss(string attribute)
    {
        if (SvgTransformList.ParseTransformList(attribute) is not { } list)
        {
            return null;
        }

        if (list.Count == 0)
        {
            return "none";
        }

        var text = new StringBuilder();
        foreach (var f in list)
        {
            text.Append(CultureInfo.InvariantCulture, $"matrix({f.A:R},{f.B:R},{f.C:R},{f.D:R},{f.E:R},{f.F:R}) ");
        }

        return text.ToString();
    }

    private const string SvgNamespace = "http://www.w3.org/2000/svg";

    // Below every layer index and the unlayered index, so any author rule wins.
    private const int PresentationAttributeLayerIndex = int.MinValue;

    private static readonly string[] s_svgPresentationAttributes =
    [
        "fill", "fill-opacity", "fill-rule", "stroke", "stroke-width", "stroke-opacity", "stroke-dasharray",
        "stroke-dashoffset", "stroke-linecap", "stroke-linejoin", "stroke-miterlimit", "stop-color", "stop-opacity",
        "paint-order", "marker-start", "marker-mid", "marker-end", "clip-rule", "clip-path", "mask", "filter",
        "flood-color", "flood-opacity", "opacity", "visibility", "display", "color", "font-family", "font-size",
        "font-style", "font-weight", "transform", "pointer-events", "vector-effect", "overflow",
    ];

    private static readonly (string, PropertyId)[] s_path = [("d", PropertyId.D)];
    private static readonly (string, PropertyId)[] s_circle = [("cx", PropertyId.Cx), ("cy", PropertyId.Cy), ("r", PropertyId.R)];
    private static readonly (string, PropertyId)[] s_ellipse = [("cx", PropertyId.Cx), ("cy", PropertyId.Cy), ("rx", PropertyId.Rx), ("ry", PropertyId.Ry)];
    private static readonly (string, PropertyId)[] s_size = [("width", PropertyId.Width), ("height", PropertyId.Height)];
    private static readonly (string, PropertyId)[] s_positioned = [("x", PropertyId.X), ("y", PropertyId.Y), .. s_size];
    private static readonly (string, PropertyId)[] s_rect = [.. s_positioned, ("rx", PropertyId.Rx), ("ry", PropertyId.Ry)];

    // SVG 2 §7: the same names on text, gradients and masks are attributes only.
    public static ReadOnlySpan<(string Name, PropertyId Id)> SvgGeometryProperties(Element element) => element switch
    {
        Dom.Svg.SvgRectElement => s_rect,
        Dom.Svg.SvgPathElement => s_path,
        Dom.Svg.SvgCircleElement => s_circle,
        Dom.Svg.SvgEllipseElement => s_ellipse,
        Dom.Svg.SvgImageElement or Dom.Svg.SvgForeignObjectElement or Dom.Svg.SvgUseElement => s_positioned,
        Dom.Svg.SvgSvgElement { ParentElement.Namespace: not SvgNamespace } or Dom.Svg.SvgSvgElement { ParentNode: Document } => s_size,
        _ => [],
    };

    private static readonly System.Collections.Frozen.FrozenSet<string> s_svgPresentationAttributeNames =
        System.Collections.Frozen.FrozenSet.ToFrozenSet(s_svgPresentationAttributes, StringComparer.Ordinal);

    /// <summary>Whether attribute <paramref name="name"/> of <paramref name="element"/> is a
    /// presentation attribute, which the cascade reads as a declaration whatever the selectors
    /// name.</summary>
    internal static bool IsPresentationAttribute(Element element, string name)
    {
        if (element.Namespace != SvgNamespace)
        {
            return false;
        }

        foreach (var (attribute, _) in SvgGeometryProperties(element))
        {
            if (attribute == name)
            {
                return true;
            }
        }

        return s_svgPresentationAttributeNames.Contains(name);
    }

    private static bool UsesCurrentBase(Element element, IReadOnlyList<CssDeclaration>? inlineDeclarations)
    {
        var current = element.OwnerDocument?.BaseUrl;
        if (inlineDeclarations is null)
        {
            return element.InlineStyleBaseUrl == current;
        }

        for (var i = 0; i < inlineDeclarations.Count; i++)
        {
            if (inlineDeclarations[i].BaseUrl is { } url && url != current)
            {
                return false;
            }
        }

        return true;
    }

    private static void AddDeclarations(
        Element element,
        IReadOnlyList<CssDeclaration> declarations,
        StyleOrigin origin,
        bool inline,
        Specificity specificity,
        Dictionary<PropertyId, List<CascadedValue>> candidates,
        Dictionary<string, List<CustomPropertyValue>> customCandidates,
        ref int order,
        int layerIndex,
        string? layerPath,
        int contextRank,
        int scopeProximity,
        PseudoProperties.Set restricted = PseudoProperties.Set.None)
    {
        var ruleOrder = order;
        if (contextRank != OwnTreeContextRank)
        {
            declarations = ArbitrarySubstitution.WithProjectedCalls(declarations, contextRank);
        }
        foreach (var source in declarations)
        {
            var declaration = inline && element.InlineStyleBaseUrl is { } url ? ComputedUrls.WithBase(source, url) : source;
            var currentOrder = order++;
            if (declaration.Name.StartsWith("--", StringComparison.Ordinal))
            {
                var custom = new CustomPropertyValue(
                    declaration.Value,
                    declaration.Important,
                    origin,
                    inline,
                    specificity,
                    currentOrder,
                    layerIndex,
                    layerPath)
                {
                    RuleOrder = ruleOrder,
                    ContextRank = contextRank,
                    ScopeProximity = scopeProximity,
                };
                if (!customCandidates.TryGetValue(declaration.Name, out var list))
                {
                    customCandidates[declaration.Name] = list = new List<CustomPropertyValue>();
                }

                list.Add(custom);
                continue;
            }

            // A sheet's declarations outlive this compute and parse the same way
            // for every element they match. An inline style is parsed per call.
            var userAgentName = origin == StyleOrigin.UserAgent && declaration.Name.Equals("view-transition-name", StringComparison.OrdinalIgnoreCase);
            var parsedDeclarations = inline || userAgentName
                ? PropertyRegistry.ParseForOrigin(declaration, userAgentName)
                : s_parsedDeclarations.GetValue(declaration, ParseDeclaration);
            foreach (var parsed in parsedDeclarations)
            {
                if (restricted != PseudoProperties.Set.None && !PseudoProperties.Allows(restricted, parsed.Id))
                {
                    continue;
                }

                var candidate = new CascadedValue(
                    ComputedUrls.Resolve(parsed.Value, element, declaration.BaseUrl),
                    parsed.Important,
                    origin,
                    inline,
                    specificity,
                    currentOrder,
                    layerIndex,
                    layerPath)
                {
                    RuleOrder = ruleOrder,
                    ContextRank = contextRank,
                    ScopeProximity = scopeProximity,
                };
                AddCandidate(candidates, parsed.Id, candidate);
            }
        }
    }

    private static void AddCandidate(Dictionary<PropertyId, List<CascadedValue>> candidates, PropertyId id, CascadedValue candidate)
    {
        if (!candidates.TryGetValue(id, out var list))
        {
            candidates[id] = list = new List<CascadedValue>();
        }

        list.Add(candidate);
    }

    private static readonly ConditionalWeakTable<CssDeclaration, PropertyDeclaration[]> s_parsedDeclarations = new();

    private static PropertyDeclaration[] ParseDeclaration(CssDeclaration declaration)
        => [.. PropertyRegistry.Parse(declaration)];

    private static CssValue ResolveSpecialKeywords(
        CascadedValue cascaded,
        PropertyId property,
        ComputedStyle? parentStyle,
        Dictionary<PropertyId, List<CascadedValue>> allCandidates,
        ref ArbitrarySubstitution.Scope substitution,
        out CascadedValue source)
    {
        source = cascaded;
        RollbackSearch<CascadedValue>? search = null;
        while (true)
        {
            // Typed arguments of the font-size declaration need the
            // parent's metrics before other lengths use this element's font.
            if (property == PropertyId.FontSize && source.Value is CssPendingSubstitution
                && substitution.Identifiers is { Engine: { } engine, FontLengths: null } identifiers)
            {
                identifiers.FontLengths = engine.FontSizeContext(
                    parentStyle?.LengthContext, parentStyle is null ? 16 : ParentFontPx(parentStyle),
                    parentStyle?.RootFontSizePx ?? 16,
                    engine.ResolveContainerSize(substitution.Element));
            }
            var value = source.Value is CssPendingSubstitution pending
                ? ArbitrarySubstitution.Resolve(pending, ref substitution) ?? UnsetKeyword
                : source.Value;
            switch (value)
            {
                case CssKeyword { Name: "inherit" } when parentStyle is not null:
                    return parentStyle.Get(property);
                case CssKeyword { Name: "initial" }:
                    return PropertyRegistry.InitialValue(property);
                case CssKeyword { Name: "inherit" or "unset" }:
                    return DefaultForProperty(property, parentStyle);
                case CssKeyword { Name: "revert" or "revert-layer" or "revert-rule" } revert:
                    search ??= new RollbackSearch<CascadedValue>(allCandidates[property]);
                    if (search.Previous(revert.Name) is not { } previous)
                    {
                        return DefaultForProperty(property, parentStyle);
                    }
                    source = previous;
                    break;
                default:
                    return value;
            }
        }
    }

    /// <summary>
    /// The computed value of <paramref name="dependent"/> with its references
    /// substituted from <paramref name="customProperties"/>, the custom
    /// properties of <paramref name="element"/> for one animation frame. The
    /// value computes as the cascade computed it, against the font-size
    /// context of <paramref name="style"/> and <paramref name="lengthContext"/>,
    /// the element's length context for the frame. <paramref name="parentValue"/>
    /// is the parent's value for the frame, which <c>inherit</c> takes.
    /// </summary>
    internal static CssValue ComputeFrameValue(
        VarDependent dependent,
        IReadOnlyDictionary<string, IReadOnlyList<CssComponentValue>> customProperties,
        Element element,
        ComputedStyle style,
        CssResolutionContext lengthContext,
        CssValue? parentValue,
        ArbitrarySubstitution.IdentifierContext? identifiers = null)
    {
        var property = dependent.Property;
        lengthContext = PropertyContext(property, lengthContext, style.FontSizeContext);

        // Re-evaluate pending declarations at each step with the frame's
        // custom properties. A substitution can itself change the rollback.
        RollbackSearch<CascadedValue>? search = null;
        var source = dependent.Rollback.Winner;
        CssValue value;
        while (true)
        {
            value = source.Value is CssPendingSubstitution pending
                ? ArbitrarySubstitution.ResolveForFrame(pending, customProperties, element, lengthContext, identifiers) ?? UnsetKeyword
                : source.Value;
            if (value is not CssKeyword { Name: "revert" or "revert-layer" or "revert-rule" } revert)
            {
                break;
            }

            search ??= new RollbackSearch<CascadedValue>(dependent.Rollback.Competing);
            if (search.Previous(revert.Name) is not { } previous)
            {
                value = UnsetKeyword;
                break;
            }
            source = previous;
        }

        switch (value)
        {
            case CssKeyword { Name: "initial" }:
                return PropertyRegistry.InitialValue(property);
            case CssKeyword { Name: "inherit" }:
            case CssKeyword { Name: "unset" } when PropertyRegistry.Inherits(property):
                return parentValue ?? PropertyRegistry.InitialValue(property);
            case CssKeyword { Name: "unset" }:
                return PropertyRegistry.InitialValue(property);
        }

        switch (property)
        {
            case PropertyId.FontSize:
                return new CssLength(ResolveFontSizeValue(value, style.FontSizeContext.FontSizePx, style.FontSizeContext), CssLengthUnit.Px);
            case PropertyId.LineHeight:
                return CssCalcResolver.Resolve(value, lengthContext with { LineHeightPx = style.FontSizeContext.LineHeightPx });
            case PropertyId.FontWeight:
                var inheritedWeight = parentValue is CssNumber weight ? weight.Value : FontWeightValue.Normal;
                value = CssCalcResolver.Resolve(value, lengthContext);
                return FontWeightValue.Compute(value, inheritedWeight) is { } computedWeight ? new CssNumber(computedWeight) : value;
            case PropertyId.FontStretch:
                return ComputedFontSelection.ComputeWidth(CssCalcResolver.Resolve(value, lengthContext));
            case PropertyId.TextShadow:
                return CssShadowShape.ComputedTextShadow(CssCalcResolver.Resolve(value, lengthContext));
        }

        value = CssCalcResolver.Resolve(value, lengthContext);
        return Array.IndexOf(TransformListProperties, property) >= 0
            ? TransformParser.ToComputedValue(property, value) ?? PropertyRegistry.InitialValue(property)
            : value;
    }

    private static VarDependents? CollectVarDependents(
        List<VarDependent>? properties,
        List<PropertyId>? inherited,
        Dictionary<string, IReadOnlyList<CssComponentValue>> declaredCustomProperties)
    {
        var retainCustomProperties = false;
        foreach (var value in declaredCustomProperties.Values)
        {
            if (CssValueParser.ContainsSubstitutionFunction(value) || PropertyRegistry.CssWideKeyword(value) == "initial")
            {
                retainCustomProperties = true;
                break;
            }
        }

        return properties is null && inherited is null && !retainCustomProperties
            ? null
            : new VarDependents(
                (IReadOnlyList<VarDependent>?)properties ?? [],
                (IReadOnlyList<PropertyId>?)inherited ?? [],
                retainCustomProperties ? declaredCustomProperties : null);
    }

    private static readonly CssKeyword UnsetKeyword = new("unset");
    private static readonly CssKeyword AutoOverflow = new("auto");

    // Shared by every element that declares no custom property; never written.
    private static readonly Dictionary<string, IReadOnlyList<CssComponentValue>> s_noDeclaredCustomProperties = new(StringComparer.Ordinal);

    private static readonly IReadOnlyList<CssComponentValue> UnsetTokens =
        [new CssTokenValue(new CssToken(CssTokenType.Ident, "unset"))];

    private static CssValue DefaultForProperty(PropertyId property, ComputedStyle? parentStyle)
    {
        if (PropertyRegistry.Inherits(property) && parentStyle is not null)
        {
            return parentStyle.Get(property);
        }

        return PropertyRegistry.InitialValue(property);
    }

    /// <summary>
    /// Substitutes a keyframe value against the custom properties of the
    /// animated <paramref name="element"/>. Returns null when the declaration is
    /// invalid at computed-value time. The sampler resolves CSS-wide keywords
    /// against the animated element, including keywords from substitution.
    /// </summary>
    internal static CssValue? ResolveKeyframeValue(
        CssValue value,
        IReadOnlyDictionary<string, IReadOnlyList<CssComponentValue>> customProperties,
        Element element,
        CssResolutionContext? lengths = null,
        ArbitrarySubstitution.IdentifierContext? identifiers = null)
    {
        if (value is not CssPendingSubstitution pending)
        {
            return ComputedUrls.Resolve(value, element);
        }

        return ArbitrarySubstitution.Resolve(pending, customProperties, element, lengths, identifiers);
    }

    // Physical sides indexed 0=Top, 1=Right, 2=Bottom, 3=Left.
    private static readonly PropertyId[] MarginSides = [PropertyId.MarginTop, PropertyId.MarginRight, PropertyId.MarginBottom, PropertyId.MarginLeft];
    private static readonly PropertyId[] PaddingSides = [PropertyId.PaddingTop, PropertyId.PaddingRight, PropertyId.PaddingBottom, PropertyId.PaddingLeft];
    private static readonly PropertyId[] ScrollMarginSides = [PropertyId.ScrollMarginTop, PropertyId.ScrollMarginRight, PropertyId.ScrollMarginBottom, PropertyId.ScrollMarginLeft];
    private static readonly PropertyId[] ScrollPaddingSides = [PropertyId.ScrollPaddingTop, PropertyId.ScrollPaddingRight, PropertyId.ScrollPaddingBottom, PropertyId.ScrollPaddingLeft];
    private static readonly PropertyId[] InsetSides = [PropertyId.Top, PropertyId.Right, PropertyId.Bottom, PropertyId.Left];
    private static readonly PropertyId[] BorderWidthSides = [PropertyId.BorderTopWidth, PropertyId.BorderRightWidth, PropertyId.BorderBottomWidth, PropertyId.BorderLeftWidth];
    private static readonly PropertyId[] BorderStyleSides = [PropertyId.BorderTopStyle, PropertyId.BorderRightStyle, PropertyId.BorderBottomStyle, PropertyId.BorderLeftStyle];
    private static readonly PropertyId[] BorderColorSides = [PropertyId.BorderTopColor, PropertyId.BorderRightColor, PropertyId.BorderBottomColor, PropertyId.BorderLeftColor];

    // CSS Logical Properties 1 §2-§4 / CSS Writing Modes §6: resolve the
    // flow-relative → physical mapping for a given `writing-mode` + `direction`.
    // For horizontal-tb + ltr this reproduces the classic LTR table exactly.
    // One map per orientation, built on first use and read by every element after.
    private static readonly Dictionary<PropertyId, PropertyId>?[] s_logicalToPhysical = new Dictionary<PropertyId, PropertyId>[8];

    private static Dictionary<PropertyId, PropertyId> LogicalToPhysical(string writingMode, string direction)
    {
        var vertical = writingMode.StartsWith("vertical", StringComparison.OrdinalIgnoreCase)
            || writingMode.StartsWith("sideways", StringComparison.OrdinalIgnoreCase);
        var rl = writingMode is "vertical-rl" or "sideways-rl";
        var ltr = !direction.Equals("rtl", StringComparison.OrdinalIgnoreCase) ^ (writingMode == "sideways-lr");
        var slot = (vertical ? 4 : 0) | (rl ? 2 : 0) | (ltr ? 1 : 0);
        return s_logicalToPhysical[slot] ??= BuildLogicalToPhysical(vertical, rl, ltr);
    }

    /// <summary>Maps a logical property to its physical side for this style.</summary>
    public static PropertyId PhysicalProperty(ComputedStyle style, PropertyId property)
    {
        var mode = (style.Get(PropertyId.WritingMode) as CssKeyword)?.Name ?? "horizontal-tb";
        var direction = (style.Get(PropertyId.Direction) as CssKeyword)?.Name ?? "ltr";
        return LogicalToPhysical(mode, direction).GetValueOrDefault(property, property);
    }

    private static Dictionary<PropertyId, PropertyId> BuildLogicalToPhysical(bool vertical, bool rl, bool ltr)
    {

        // Block axis: horizontal-tb → top/bottom; vertical-rl → right/left; vertical-lr → left/right.
        int blockStart, blockEnd;
        if (!vertical) { blockStart = 0; blockEnd = 2; }
        else if (rl) { blockStart = 1; blockEnd = 3; }
        else { blockStart = 3; blockEnd = 1; }

        // Inline axis: horizontal modes run left/right; vertical modes run top/bottom.
        // `direction` orients start/end along the inline axis.
        int inlineStart, inlineEnd;
        if (!vertical) { (inlineStart, inlineEnd) = ltr ? (3, 1) : (1, 3); }
        else { (inlineStart, inlineEnd) = ltr ? (0, 2) : (2, 0); }

        var map = new Dictionary<PropertyId, PropertyId>
        {
            [PropertyId.MarginBlockStart] = MarginSides[blockStart],
            [PropertyId.MarginBlockEnd] = MarginSides[blockEnd],
            [PropertyId.MarginInlineStart] = MarginSides[inlineStart],
            [PropertyId.MarginInlineEnd] = MarginSides[inlineEnd],
            [PropertyId.PaddingBlockStart] = PaddingSides[blockStart],
            [PropertyId.PaddingBlockEnd] = PaddingSides[blockEnd],
            [PropertyId.PaddingInlineStart] = PaddingSides[inlineStart],
            [PropertyId.PaddingInlineEnd] = PaddingSides[inlineEnd],
            [PropertyId.ScrollMarginBlockStart] = ScrollMarginSides[blockStart],
            [PropertyId.ScrollMarginBlockEnd] = ScrollMarginSides[blockEnd],
            [PropertyId.ScrollMarginInlineStart] = ScrollMarginSides[inlineStart],
            [PropertyId.ScrollMarginInlineEnd] = ScrollMarginSides[inlineEnd],
            [PropertyId.ScrollPaddingBlockStart] = ScrollPaddingSides[blockStart],
            [PropertyId.ScrollPaddingBlockEnd] = ScrollPaddingSides[blockEnd],
            [PropertyId.ScrollPaddingInlineStart] = ScrollPaddingSides[inlineStart],
            [PropertyId.ScrollPaddingInlineEnd] = ScrollPaddingSides[inlineEnd],
            [PropertyId.InsetBlockStart] = InsetSides[blockStart],
            [PropertyId.InsetBlockEnd] = InsetSides[blockEnd],
            [PropertyId.InsetInlineStart] = InsetSides[inlineStart],
            [PropertyId.InsetInlineEnd] = InsetSides[inlineEnd],
            [PropertyId.BorderBlockStartWidth] = BorderWidthSides[blockStart],
            [PropertyId.BorderBlockEndWidth] = BorderWidthSides[blockEnd],
            [PropertyId.BorderInlineStartWidth] = BorderWidthSides[inlineStart],
            [PropertyId.BorderInlineEndWidth] = BorderWidthSides[inlineEnd],
            [PropertyId.BorderBlockStartStyle] = BorderStyleSides[blockStart],
            [PropertyId.BorderBlockEndStyle] = BorderStyleSides[blockEnd],
            [PropertyId.BorderInlineStartStyle] = BorderStyleSides[inlineStart],
            [PropertyId.BorderInlineEndStyle] = BorderStyleSides[inlineEnd],
            [PropertyId.BorderBlockStartColor] = BorderColorSides[blockStart],
            [PropertyId.BorderBlockEndColor] = BorderColorSides[blockEnd],
            [PropertyId.BorderInlineStartColor] = BorderColorSides[inlineStart],
            [PropertyId.BorderInlineEndColor] = BorderColorSides[inlineEnd],
            // Corner radii: each logical corner = the physical corner touching both named sides.
            [PropertyId.BorderStartStartRadius] = CornerRadius(blockStart, inlineStart),
            [PropertyId.BorderStartEndRadius] = CornerRadius(blockStart, inlineEnd),
            [PropertyId.BorderEndStartRadius] = CornerRadius(blockEnd, inlineStart),
            [PropertyId.BorderEndEndRadius] = CornerRadius(blockEnd, inlineEnd),
            [PropertyId.OverflowInline] = vertical ? PropertyId.OverflowY : PropertyId.OverflowX,
            [PropertyId.OverflowBlock] = vertical ? PropertyId.OverflowX : PropertyId.OverflowY,
            [PropertyId.OverscrollBehaviorInline] = vertical ? PropertyId.OverscrollBehaviorY : PropertyId.OverscrollBehaviorX,
            [PropertyId.OverscrollBehaviorBlock] = vertical ? PropertyId.OverscrollBehaviorX : PropertyId.OverscrollBehaviorY,
            // Sizing: inline-size is width in horizontal modes, height in vertical (block swapped).
            [PropertyId.InlineSize] = vertical ? PropertyId.Height : PropertyId.Width,
            [PropertyId.BlockSize] = vertical ? PropertyId.Width : PropertyId.Height,
            [PropertyId.MinInlineSize] = vertical ? PropertyId.MinHeight : PropertyId.MinWidth,
            [PropertyId.MinBlockSize] = vertical ? PropertyId.MinWidth : PropertyId.MinHeight,
            [PropertyId.MaxInlineSize] = vertical ? PropertyId.MaxHeight : PropertyId.MaxWidth,
            [PropertyId.MaxBlockSize] = vertical ? PropertyId.MaxWidth : PropertyId.MaxHeight,
            [PropertyId.ContainIntrinsicInlineSize] = vertical ? PropertyId.ContainIntrinsicHeight : PropertyId.ContainIntrinsicWidth,
            [PropertyId.ContainIntrinsicBlockSize] = vertical ? PropertyId.ContainIntrinsicWidth : PropertyId.ContainIntrinsicHeight,
        };
        return map;
    }

    // The physical corner-radius property at the intersection of two physical
    // sides (one vertical: Top/Bottom, one horizontal: Left/Right).
    private static PropertyId CornerRadius(int sideA, int sideB)
    {
        var top = sideA == 0 || sideB == 0;
        var left = sideA == 3 || sideB == 3;
        var right = sideA == 1 || sideB == 1;
        if (top)
        {
            return left ? PropertyId.BorderTopLeftRadius : PropertyId.BorderTopRightRadius;
        }

        return right ? PropertyId.BorderBottomRightRadius : PropertyId.BorderBottomLeftRadius;
    }

    // Resolve a keyword-valued, inherited property (writing-mode / direction)
    // before final winner selection: pick the strongest candidate, else inherit
    // from the parent, else the given initial keyword.
    private static string ResolveKeywordEarly(
        PropertyId id,
        Dictionary<PropertyId, List<CascadedValue>> allCandidates,
        ComputedStyle? parentStyle,
        string initial,
        ref ArbitrarySubstitution.Scope substitution)
    {
        if (allCandidates.TryGetValue(id, out var list) && Strongest(list) is { } best)
        {
            if (ResolveSpecialKeywords(best, id, parentStyle, allCandidates, ref substitution, out _) is CssKeyword k
                && !IsCssWideKeyword(k.Name))
            {
                return k.Name;
            }
        }
        if (parentStyle is not null && parentStyle.Get(id) is CssKeyword pk)
        {
            return pk.Name;
        }

        return initial;
    }

    private static bool IsCssWideKeyword(string name)
        => PropertyRegistry.IsCssWideKeyword(name);

    private static void MergeLogicalIntoPhysical(
        Dictionary<PropertyId, List<CascadedValue>> allCandidates,
        Dictionary<PropertyId, PropertyId> logicalToPhysical)
    {
        foreach (var (logical, physical) in logicalToPhysical)
        {
            if (!allCandidates.TryGetValue(logical, out var logicalList) || logicalList.Count == 0)
            {
                continue;
            }

            if (!allCandidates.TryGetValue(physical, out var physicalList))
            {
                allCandidates[physical] = physicalList = new List<CascadedValue>();
            }

            physicalList.AddRange(logicalList);
            logicalList.Clear();
        }
    }

    internal sealed record CascadedValue(
        CssValue Value,
        bool Important,
        StyleOrigin Origin,
        bool Inline,
        Specificity Specificity,
        int Order,
        int LayerIndex,
        string? LayerPath = null) : ICascadeCandidate<CascadedValue>
    {
        public required int RuleOrder { get; init; }

        /// <summary>The nesting of the declaration's tree context among the
        /// contexts that style the element: a larger value is further in.</summary>
        public required int ContextRank { get; init; }

        /// <summary>CSS Cascade 6 §6.3: generations from the element up to the
        /// scoping root of the declaration's rule; a smaller value wins.</summary>
        public required int ScopeProximity { get; init; }

        public bool IsStrongerThan(CascadedValue other)
        {
            var origin = OriginRank(Origin, Important).CompareTo(OriginRank(other.Origin, other.Important));
            if (origin != 0)
            {
                return origin > 0;
            }

            // CSS Cascade 5 §6.1 "Context": the outer context wins for normal
            // declarations, the inner one for important declarations.
            if (ContextRank != other.ContextRank)
            {
                return Important ? ContextRank > other.ContextRank : ContextRank < other.ContextRank;
            }

            if (Inline != other.Inline)
            {
                return Inline;
            }
            // Layer: per spec, layered styles are weaker than unlayered (non-important);
            // for !important the order is inverted.
            var layer = LayerOrder.Compare(LayerPath, LayerIndex, other.LayerPath, other.LayerIndex);
            if (layer != 0)
            {
                return Important ? layer < 0 : layer > 0;
            }

            var specificity = Specificity.CompareTo(other.Specificity);
            if (specificity != 0)
            {
                return specificity > 0;
            }

            if (ScopeProximity != other.ScopeProximity)
            {
                return ScopeProximity < other.ScopeProximity;
            }

            return Order > other.Order;
        }
    }

    private sealed record CustomPropertyValue(
        IReadOnlyList<CssComponentValue> Value,
        bool Important,
        StyleOrigin Origin,
        bool Inline,
        Specificity Specificity,
        int Order,
        int LayerIndex,
        string? LayerPath = null) : ICascadeCandidate<CustomPropertyValue>
    {
        public required int RuleOrder { get; init; }

        public required int ContextRank { get; init; }

        public required int ScopeProximity { get; init; }

        public bool IsStrongerThan(CustomPropertyValue other)
        {
            var origin = OriginRank(Origin, Important).CompareTo(OriginRank(other.Origin, other.Important));
            if (origin != 0)
            {
                return origin > 0;
            }

            if (ContextRank != other.ContextRank)
            {
                return Important ? ContextRank > other.ContextRank : ContextRank < other.ContextRank;
            }

            if (Inline != other.Inline)
            {
                return Inline;
            }

            var layer = LayerOrder.Compare(LayerPath, LayerIndex, other.LayerPath, other.LayerIndex);
            if (layer != 0)
            {
                return Important ? layer < 0 : layer > 0;
            }

            var specificity = Specificity.CompareTo(other.Specificity);
            if (specificity != 0)
            {
                return specificity > 0;
            }

            if (ScopeProximity != other.ScopeProximity)
            {
                return ScopeProximity < other.ScopeProximity;
            }

            return Order > other.Order;
        }
    }

    private interface ICascadeCandidate<in T>
    {
        StyleOrigin Origin { get; }

        bool Inline { get; }

        int ContextRank { get; }

        int LayerIndex { get; }

        int RuleOrder { get; }

        bool IsStrongerThan(T other);
    }

    // Tree context ranks of the declarations that style one element, in
    // shadow-including tree order: the trees of the hosts whose ::part() rules
    // reach it rank below its own tree, the trees of the slots it is assigned
    // to above, and the shadow tree it hosts above those.
    private const int OwnTreeContextRank = 0;
    private const int HostedTreeContextRank = 1 << 16;

    // CSS Cascade 6 §6.3: an unscoped declaration has infinite proximity.
    private const int UnscopedProximity = int.MaxValue;

    private static int OriginRank(StyleOrigin origin, bool important)
        => (origin, important) switch
        {
            (StyleOrigin.UserAgent, false) => 0,
            (StyleOrigin.User, false) => 1,
            (StyleOrigin.Author, false) => 2,
            (StyleOrigin.Author, true) => 3,
            (StyleOrigin.User, true) => 4,
            (StyleOrigin.UserAgent, true) => 5,
            _ => 0,
        };
}

internal static partial class StyleEngineLog
{
    [LoggerMessage(Level = LogLevel.Warning, Message = "dropping rule with invalid selector: {Reason}")]
    public static partial void InvalidSelector(ILogger logger, string reason);
}

internal enum RuleConditionKind
{
    Media,
    Supports,
    Container,
}

internal sealed class RuleCondition
{
    public RuleCondition(RuleConditionKind kind, AtRule rule, SelectorParseContext? selectors = null)
    {
        Kind = kind;

        switch (kind)
        {
            case RuleConditionKind.Media:
                QueryList = TryParseMediaQueryList(rule.Prelude);
                break;
            case RuleConditionKind.Supports:
                SupportsResult = TryEvaluateSupports(rule.Prelude, selectors ?? SelectorParseContext.Default);
                break;
            case RuleConditionKind.Container:
                ContainerQueries = ContainerQueryCondition.ParseList(rule.Prelude);
                break;
        }
    }

    public RuleConditionKind Kind { get; }
    public MediaQueryList? QueryList { get; }
    public IReadOnlyList<ContainerQueryCondition> ContainerQueries { get; } = [];
    public bool SupportsResult { get; }

    private static MediaQueryList? TryParseMediaQueryList(IReadOnlyList<CssComponentValue> values)
    {
        try
        {
            return MediaQueryParser.ParseList(values);
        }
        catch
        {
            return null;
        }
    }

    private static bool TryEvaluateSupports(IReadOnlyList<CssComponentValue> values, SelectorParseContext selectors)
    {
        try
        {
            return SupportsEvaluator.Evaluate(values, selectors);
        }
        catch
        {
            return false;
        }
    }
}
