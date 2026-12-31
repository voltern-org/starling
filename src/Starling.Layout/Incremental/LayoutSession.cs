using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Starling.Common.Diagnostics;
using Starling.Css.Cascade;
using Starling.Css.Properties;
using Starling.Css.Values;
using Starling.Css.WebAnimations;
using Starling.Dom;
using Starling.Layout.Block;
using Starling.Layout.Box;
using Starling.Layout.Position;
using Starling.Layout.Text;
using Starling.Layout.Tree;
using AnimatedProperty = Starling.Css.Animations.AnimatedProperty;

namespace Starling.Layout.Incremental;

/// <summary>
/// A persistent layout context that lays a document out once and then, on each
/// later frame, recomputes only the subtrees a mutation touched — the core of
/// incremental layout (see the incremental-layout plan §3, §5–6).
/// </summary>
/// <remarks>
/// <para>The session retains the box tree and an element/text-node → box map
/// across frames. Each frame it drains the document's
/// <see cref="Document.DrainLayoutMutations">layout-mutation batch</see>,
/// marks the changed subtrees (and any element with an in-flight
/// animation/transition, whose style changes off the clock) dirty along the
/// root-to-change path, then re-runs the block pass. Clean subtrees with an
/// unchanged constraint space are reused in place — repositioned in O(1)
/// because every <see cref="Box.Box.Frame"/> is parent-relative, never
/// recomputed or re-shaped.</para>
/// <para>Soundness comes from the reuse key: a box is reused only when it is
/// not on a dirty path <em>and</em> its constraint space is unchanged. Anything
/// the reconciler cannot prove safe — a structural change, a display-level flip,
/// a viewport resize, an unmapped target — falls back to a full rebuild, which
/// is always correct. The dual-run verifier (<c>LayoutVerifier</c>)
/// guards the whole thing: incremental output is checked against a full rebuild.</para>
/// </remarks>
public sealed class LayoutSession
{
    private StyleEngine _style;
    private readonly IImageResolver _images;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger _log;

    // Persistent across frames: the retained tree and its lookup maps.
    private readonly Dictionary<Element, Box.Box> _elementMap = new();

    // Whether the retained tree's generated text reads a counter, and whether
    // a rebuild since the last recount may have moved a counter.
    private bool _countersInUse;
    private bool _needsRecount;

    // The elements with a counter use in their subtree of the retained tree. An
    // element stays in the set after a rebuild of a descendant removes the use.
    private readonly HashSet<Element> _counterUsers = [];
    private readonly Dictionary<Starling.Dom.Text, TextBox> _textMap = new();
    private BlockBox? _root;
    private Size _viewport;

    // Scroll-measurement scoping.
    // The sink collects the scroll containers a relayout actually re-laid (via
    // BlockLayout.NoteRelaid); the scratch list audits store entries against
    // the live tree. Both are reused across frames — no per-frame allocation.
    private readonly List<Box.Box> _relaidScrollers = [];
    private readonly List<Element> _scrollEntryScratch = [];
    private readonly List<Element> _builtScrollers = [];

    // True while the per-box scroll-extent caches mirror the retained tree:
    // set after any pass that measured with a store attached, cleared by a
    // pass that relaid without one (its invalidation hooks were off). While
    // false, the next measured pass runs the full, cache-distrusting measure.
    private bool _scrollCachesCoherent;

    // Set while the retained tree is what a script layout from scratch builds.
    private ScriptBuild? _scriptBuild;

    // The cascade cache of the last full build's final pass.

    // Elements whose subtrees the next script layout restyles because the
    // session switched to an engine with other sheets.
    private readonly List<Element> _ruleChangeRoots = [];
    private StyleEngine.RuleInputs? _frameRules;
    private ITextMeasurer? _frameMeasurer;

    // The retained styles the tree was last built or restyled from by
    // LayoutFrame, and the document's style change drain count after it.
    private CascadeCache? _frameStyles;
    private int _frameDrains;

    // The image resolver version the tree's replaced boxes were sized with.
    private int _frameImages;

    // The image resolver version when the retained tree was last built in full. A splice builds only some boxes, so
    // only a full build brings every replaced box up to date.
    private int _treeImages;

    // The elements whose boxes hold styles composed at the last frame's time,
    // which Layout and LayoutFrame both build again once they stop.
    private HashSet<Element> _frameAnimated = new(ReferenceEqualityComparer.Instance);

    // The boxes the last restyled frame changed in paint alone, or null when
    // it changed other boxes.
    private List<PaintDamage>? _framePaintOnly;

    /// <summary>The box the retained tree holds for <paramref name="element"/>,
    /// or null when it has none.</summary>
    public Box.Box? BoxOf(Element element) => _elementMap.GetValueOrDefault(element);

    /// <summary>The text run the retained tree last built for <paramref name="text"/>, or null when it
    /// has none. The run may have left the tree since; check that it is under <see cref="Root"/>.</summary>
    public TextBox? BoxOf(Starling.Dom.Text text) => _textMap.GetValueOrDefault(text);

    // The paint-only changes since TakePaintDamage, or null when a layout since
    // changed anything else.
    private List<PaintDamage>? _paintDamage;

    /// <summary>The boxes whose style changed in paint alone since the last call, each with the style
    /// it was painted with before. Null when a layout since then built, moved or resized any box, or
    /// on the first call. A box's subtree paints only where it painted before or paints now.</summary>
    public IReadOnlyList<PaintDamage>? TakePaintDamage()
    {
        var damage = _paintDamage;
        _paintDamage = [];
        return damage;
    }

    public LayoutSession(StyleEngine style, IImageResolver? images = null, ILoggerFactory? loggerFactory = null)
    {
        ArgumentNullException.ThrowIfNull(style);
        _style = style;
        _images = images ?? NullImageResolver.Instance;
        _loggerFactory = loggerFactory ?? NullLoggerFactory.Instance;
        _log = _loggerFactory.CreateLogger<LayoutSession>();
    }

    /// <summary>The retained box tree's root, or null before the first layout.</summary>
    public BlockBox? Root => _root;

    /// <summary>Advances whenever a layout changes the tree under <see cref="Root"/>: a
    /// rebuild, a relayout, or a script layout. Equal versions mean equal geometry.</summary>
    public int Version { get; private set; }

    // The elements that animate in this frame, which become _frameAnimated.
    private HashSet<Element> _animatedNow = new(ReferenceEqualityComparer.Instance);

    // The elements this frame built again.
    private readonly HashSet<Element> _relaidNow = new(ReferenceEqualityComparer.Instance);

    // The elements whose transforms animate, their boxes, and the scroll
    // containers around them, reused each frame.
    private readonly HashSet<Element> _transformAnimated = new(ReferenceEqualityComparer.Instance);
    private readonly List<Box.Box> _transformMoved = [];
    private readonly HashSet<Box.Box> _transformContainers = new(ReferenceEqualityComparer.Instance);
    private Compositor.TransformInputs? _frameTransforms;

    // What the last frame laid out with. A frame with the same inputs, no
    // mutations and nothing animated that moves geometry keeps the tree as is.
    private (ITextMeasurer Measurer, int Scroll, int Images)? _laidOutWith;

    /// <summary>The style engine every layout of this session cascades with.</summary>
    public StyleEngine Style => _style;

    /// <summary>The <see cref="LayoutFrame"/> calls that built every box.</summary>
    public int FrameRebuilds { get; private set; }

    /// <summary>Changes with each layout pass, so it holds while no box has moved.</summary>
    public int GeometryVersion { get; private set; }

    /// <summary>Changes when a restyle that keeps every box's frame changes a property
    /// <see cref="Compositor.StackingOrder.ChangesContexts"/> names.</summary>
    public int StackingVersion { get; private set; }

    /// <summary>The <see cref="LayoutFrame"/> calls that rebuilt only the boxes
    /// of restyled elements and changed child lists.</summary>
    public int FrameRestyles { get; private set; }

    /// <summary>
    /// Switch to <paramref name="style"/>, an engine for the same media and
    /// fonts whose sheets differ from <see cref="Style"/>'s, and keep the
    /// retained tree. The next <see cref="LayoutForScript"/> restyles the
    /// subtrees the changed sheets can match. Returns false, and changes
    /// nothing, when the session holds no script layout or the sheets can
    /// restyle more than such subtrees; the caller then starts a new session.
    /// </summary>
    public bool TryAdoptStyle(StyleEngine style, Document document)
    {
        ArgumentNullException.ThrowIfNull(style);
        ArgumentNullException.ThrowIfNull(document);
        if (_scriptBuild is not { } built
            || !StyleEngine.SameInteractionState(style.InteractionContext, built.Interaction)
            || style.RuleInputChangeRoots(built.Inputs, document) is not { } roots)
        {
            return false;
        }

        var inputs = style.CaptureRuleInputs();

        // The retained styles resolved cq units and container queries
        // against these sizes.
        style.ContainerSizeLookup = _style.ContainerSizeLookup;
        style.ContainerSizeReads = _style.ContainerSizeReads;
        _style = style;
        _ruleChangeRoots.AddRange(roots);
        _scriptBuild = built with { Inputs = inputs };
        return true;
    }

    /// <summary>
    /// When set, every incremental relayout is checked against a full rebuild of
    /// the same document and the first geometry divergence is logged — the plan's
    /// incremental-vs-full harness flip (§2g). Doubles layout cost, so it is a
    /// debug/CI safety net; defaults to the <c>STARLING_LAYOUT_VERIFY</c> switch.
    /// </summary>
    public bool VerifyAgainstFullRebuild { get; init; } = Verification.LayoutVerifier.Enabled;

    /// <summary>
    /// Optional per-document scroll store.
    /// Same contract as <see cref="LayoutEngine.ScrollState"/>: each
    /// <see cref="Layout"/> call runs under the store's layout gate, then
    /// measures scrollports + scrollable overflow and re-clamps stored
    /// offsets. The offset itself never enters <see cref="ConstraintSpace"/>
    /// or any other reuse key — scrolling must not dirty layout.
    /// </summary>
    public Scroll.ScrollStateStore? ScrollState { get; set; }

    /// <summary>
    /// Lay <paramref name="document"/> out at <paramref name="viewport"/>,
    /// reusing the retained tree where the mutation batch lets us. The first
    /// call (and any call the reconciler can't handle incrementally) does a full
    /// rebuild. Returns the laid-out root.
    /// </summary>
    public BlockBox Layout(
        Document document, Size viewport, ITextMeasurer measurer, double? nowMs, CancellationToken abort = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(measurer);

        var batch = document.DrainLayoutMutations();
        _paintDamage = null;

        var scroll = ScrollState;
        var laidOutWith = _laidOutWith;
        _laidOutWith = null;
        bool? reconciled = null;
        if (batch.Count == 0 && _root is { SubtreeDirty: false } && viewport == _viewport
            && laidOutWith == (measurer, scroll?.OffsetVersion ?? 0, _images.Version))
        {
            reconciled = TryReconcile(batch, nowMs);
            if (reconciled == true && !_root.SubtreeDirty)
            {
                MeasureAnimatedTransforms(scroll, viewport, nowMs);
                _laidOutWith = laidOutWith;
                return _root;
            }
        }

        var laidOut = false;
        scroll?.BeginLayoutPass();
        try
        {
            ResetScrollQueue(); // an aborted earlier pass must not leak queue flags
            // Pessimistically mark the caches incoherent for the duration of
            // the pass: if it throws (navigation supersede, Stop abort) after
            // stamping some scrollers, their queue entries are gone and a
            // later scoped pass would never re-measure them. The success
            // paths below re-assert coherence.
            var cachesWereCoherent = _scrollCachesCoherent;
            _scrollCachesCoherent = false;

            if (_root is not null && viewport == _viewport && _treeImages == _images.Version && (reconciled ?? TryReconcile(batch, nowMs)))
            {
                // Scoped scroll measurement needs the extent caches to mirror
                // the tree, which holds only if every relayout since the last
                // full measure ran with the invalidation hooks (sink) on.
                var scoped = scroll is not null && cachesWereCoherent;
                using (StarlingTelemetry.Span("layout", "incremental.relayout"))
                {
                    RunLayout(measurer, viewport, abort, incremental: true,
                        scrollSink: scoped ? _relaidScrollers : null);
                }

                StarlingTelemetry.Counter("layout.incremental.relayout", 1);
                if (VerifyAgainstFullRebuild)
                {
                    Verify(document, viewport, measurer, nowMs, abort);
                }

                if (scoped)
                {
                    MeasureScrollScoped(scroll!, viewport);
                }
                else
                {
                    MeasureScroll(scroll, viewport);
                }

                MeasureAnimatedTransforms(scroll, viewport, nowMs);

                _scrollCachesCoherent = scroll is not null;
                laidOut = true;
                return _root;
            }

            using (StarlingTelemetry.Span("layout", "incremental.full_rebuild"))
            {
                FullBuild(document, viewport, measurer, nowMs, abort);
            }

            RecordAnimated(nowMs);

            StarlingTelemetry.Counter("layout.incremental.full_rebuild", 1);
            MeasureScroll(scroll, viewport);
            _scrollCachesCoherent = scroll is not null;
            laidOut = true;
            return _root!;
        }
        finally
        {
            Version++;
            scroll?.EndLayoutPass();
            if (laidOut)
            {
                _laidOutWith = (measurer, scroll?.OffsetVersion ?? 0, _images.Version);
            }
        }
    }

    /// <summary>
    /// Lay <paramref name="document"/> out for script reads of geometry and
    /// computed style. The result equals a layout from scratch with
    /// <see cref="Style"/>, <paramref name="measurer"/> and the session's images.
    /// </summary>
    /// <remarks>The retained tree is reused when the document's style change
    /// log lists every change since the last such layout and the selectors
    /// confine each change to a subtree: an inline style or attribute write
    /// restyles its element's subtree, or its parent's subtree under a sibling
    /// selector, and a child list or text change restyles its parent's subtree.
    /// A change that can alter a <c>:has()</c> match outside that, and an inline
    /// style write while a selector reads the <c>style</c> attribute, rebuild
    /// the document. Those subtrees are restyled and rebuilt and the changed
    /// paths laid out again. The rule inputs, container sizes, measurer and
    /// images the tree was built with must also hold; otherwise the document
    /// is rebuilt.</remarks>
    public BlockBox LayoutForScript(Document document, Size viewport, ITextMeasurer measurer, CancellationToken abort)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(measurer);

        _paintDamage = null;
        Version++;
        _laidOutWith = null;
        var missedChanges = document.StyleChangeDrains != _scriptBuild?.Drains;
        var nowMs = _style.AnimationEngine.NowMs;
        var logComplete = QueryContainers.DrainStyleChanges(document, out var changes) && !missedChanges;
        var built = _scriptBuild;
        // Cleared until this layout completes: an aborted pass leaves the tree
        // part rebuilt.
        _scriptBuild = null;
        List<Element> ruleChangeRoots = [.. _ruleChangeRoots];
        _ruleChangeRoots.Clear();

        var scroll = ScrollState;
        scroll?.BeginLayoutPass();
        try
        {
            ResetScrollQueue();
            var cachesWereCoherent = _scrollCachesCoherent;
            _scrollCachesCoherent = false;

            if (built is not null && (!logComplete || viewport != _viewport
                || !built.Holds(_style, measurer, _images) || !built.TopLayer.SequenceEqual(document.TopLayer)))
            {
                built = null;
            }

            if (built is not null && built.Animations.TimeMs != _style.AnimationEngine.ScriptLayoutInputs.TimeMs)
            {
                if (changes.Count == 0 && ruleChangeRoots.Count == 0
                    && (scroll is null || cachesWereCoherent)
                    && _root?.NeedsAnchorLayout(scroll) != true
                    && TryUpdateScriptAnimations(built.Styles, nowMs, abort))
                {
                    if (VerifyAgainstFullRebuild)
                    {
                        Verify(document, viewport, measurer, nowMs, abort);
                    }

                    _scrollCachesCoherent = scroll is not null;
                    _scriptBuild = built with { Drains = document.StyleChangeDrains, Animations = _style.AnimationEngine.ScriptLayoutInputs };
                    return _root!;
                }

                built = null;
            }

            if (built is not null
                && ResetRecount()
                && RestyleChanged(changes, ruleChangeRoots, built.Styles)
                && RecountIfNeeded(nowMs))
            {
                var scoped = scroll is not null && cachesWereCoherent;
                RunLayout(measurer, viewport, abort, incremental: true, scrollSink: scoped ? _relaidScrollers : null);
                if (QueryContainers.SizesHold(built.ContainerSizes, _root!))
                {
                    if (VerifyAgainstFullRebuild)
                    {
                        Verify(document, viewport, measurer, nowMs, abort);
                    }

                    if (scoped)
                    {
                        MeasureScrollScoped(scroll!, viewport);
                    }
                    else
                    {
                        MeasureScroll(scroll, viewport);
                    }

                    _scrollCachesCoherent = scroll is not null;
                    _scriptBuild = built with { Drains = document.StyleChangeDrains, Animations = _style.AnimationEngine.ScriptLayoutInputs };
                    return _root!;
                }

                ResetScrollQueue();
            }

            var builtStyles = FullBuild(document, viewport, measurer, nowMs, abort);
            MeasureScroll(scroll, viewport);
            _scrollCachesCoherent = scroll is not null;
            if (QueryContainers.ConvergedSizes(document) is { } sizes)
            {
                _scriptBuild = new ScriptBuild(_style.CaptureRuleInputs(), sizes, _style.ContainerSizeLookup, measurer, _images.Version)
                {
                    Drains = document.StyleChangeDrains,
                    Animations = _style.AnimationEngine.ScriptLayoutInputs,
                    Styles = builtStyles,
                    Interaction = _style.InteractionContext,
                    TopLayer = [.. document.TopLayer],
                };
            }

            return _root!;
        }
        finally
        {
            scroll?.EndLayoutPass();
        }
    }

    /// <summary>
    /// Lay <paramref name="document"/> out for a frame at <paramref name="nowMs"/>
    /// with the styles the session's last frame layout kept. Equals a layout
    /// from scratch with <see cref="Style"/>.
    /// </summary>
    /// <remarks>The styles of the elements the changes since reach are brought
    /// up to date. Each element whose style changed, or whose pseudo-elements
    /// may have, gets its box subtree built again; each parent whose children
    /// changed splices them; only the changed paths are laid out again. The
    /// first frame, a viewport change, a change log that restarted or was read
    /// by another layout, and a change no box can absorb build every box, and
    /// <see cref="FrameRebuilds"/> counts them.</remarks>
    public BlockBox LayoutFrame(Document document, Size viewport, ITextMeasurer measurer, double? nowMs, CancellationToken abort = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(measurer);

        // Control values and form state reach the boxes only through the
        // mutation batch. Recording starts here, so a frame that has a tree
        // to keep saw every mutation since that tree was built.
        var recorded = document.RecordLayoutMutations;
        document.RecordLayoutMutations = true;
        var mutations = document.DrainLayoutMutations();
        Version++;
        _laidOutWith = null;
        _scriptBuild = null;
        _ruleChangeRoots.Clear();
        var scroll = ScrollState;
        scroll?.BeginLayoutPass();
        try
        {
            ResetScrollQueue();
            var cachesWereCoherent = _scrollCachesCoherent;
            _scrollCachesCoherent = false;
            var firstPass = true;
            var restyledOnly = false;
            var rebuilt = false;
            var geometryKept = false;
            var expectedDrains = _frameDrains + 1;
            var root = QueryContainers.Layout(document, _style, retainStyles: true, pass =>
            {
                restyledOnly = firstPass
                    ? pass.RetainedChanges is { } changes
                        && recorded
                        && _root is not null
                        && ReferenceEquals(pass.Cache, _frameStyles)
                        && viewport == _viewport
                        && ReferenceEquals(measurer, _frameMeasurer)
                        && document.StyleChangeDrains == expectedDrains
                        && RestyleFrame(document, changes, mutations, pass.Cache, nowMs, imagesChanged: _images.Version != _frameImages)
                    : pass.Requeried is { } requeried
                        && ReferenceEquals(pass.Cache, _frameStyles)
                        && RequeryFrame(document, requeried, pass.Cache, nowMs);
                firstPass = false;
                _frameStyles = pass.Cache;
                if (restyledOnly)
                {
                    _treeImages = _images.Version;
                    if (_root!.NeedsAnchorLayout(scroll))
                    {
                        _framePaintOnly = null;
                    }
                    // A restyle that changed paint alone leaves every frame where the last layout put it.
                    if (_framePaintOnly is not null && !_root!.SubtreeDirty)
                    {
                        geometryKept = true;
                        return new QueryContainers.PassLayout(_root, GeometryKept: true);
                    }

                    RunLayout(measurer, viewport, abort, incremental: true,
                        scrollSink: !rebuilt && scroll is not null && cachesWereCoherent ? _relaidScrollers : null);
                    return new QueryContainers.PassLayout(_root!, GeometryKept: false);
                }

                rebuilt = true;
                ResetScrollQueue();
                _viewport = viewport;
                _elementMap.Clear();
                _textMap.Clear();
                _counterUsers.Clear();
                _treeImages = _images.Version;
                var builder = new BoxTreeBuilder(_style, _images, nowMs, _elementMap, _textMap, _counterUsers);
                _root = builder.Build(document, pass.Cache);
                _countersInUse = builder.CountersRead;
                pass.Cache.TakeRestyled();
                RunLayout(measurer, viewport, abort, incremental: true);
                return new QueryContainers.PassLayout(_root, GeometryKept: false);
            });

            _frameDrains = document.StyleChangeDrains;
            _frameImages = _images.Version;
            _frameRules = _style.CaptureRuleInputs();
            _frameMeasurer = measurer;
            restyledOnly &= !rebuilt;
            if (restyledOnly && _framePaintOnly is { } paintOnly)
            {
                _paintDamage?.AddRange(paintOnly);
                foreach (var damage in paintOnly)
                {
                    if (damage.Box.Style is not { } after || Compositor.StackingOrder.ChangesContexts(damage.Before, after))
                    {
                        StackingVersion++;
                        break;
                    }
                }
            }
            else
            {
                _paintDamage = null;
            }

            RecordAnimated(nowMs);
            if (geometryKept)
            {
                // Scroll extents and sticky constraints were measured from the same geometry.
                FrameRestyles++;
                _scrollCachesCoherent = cachesWereCoherent;
            }
            else if (restyledOnly)
            {
                FrameRestyles++;
                if (scroll is not null && cachesWereCoherent)
                {
                    MeasureScrollScoped(scroll, viewport);
                }
                else
                {
                    MeasureScroll(scroll, viewport);
                }

                _scrollCachesCoherent = scroll is not null;
            }
            else
            {
                FrameRebuilds++;
                MeasureScroll(scroll, viewport);
                _scrollCachesCoherent = scroll is not null;
            }

            if (VerifyAgainstFullRebuild)
            {
                Verify(document, viewport, measurer, nowMs, abort);
            }

            return root;
        }
        finally
        {
            scroll?.EndLayoutPass();
        }
    }

    // Rebuilds the boxes of the elements whose styles read a container size that the last pass changed.
    // Returns false when one needs every box built.
    private bool RequeryFrame(Document document, IReadOnlyList<Element> requeried, CascadeCache styles, double? nowMs)
    {
        if (document.DocumentElement is not { } documentElement)
        {
            return false;
        }

        ResetRecount();
        _framePaintOnly = null;
        _style.PrecomputeTree(documentElement, styles);
        var roots = requeried.ToHashSet();
        foreach (var root in roots)
        {
            if (!root.IsConnected || HasAncestorIn(root, roots) || IsHidden(root, styles, ownStyleKept: false))
            {
                continue;
            }

            if (MappedAncestorOrSelf(root) is not { } element || !RebuildWithin(element, styles, restyle: false, nowMs))
            {
                return false;
            }
        }

        return RecountIfNeeded(nowMs);
    }

    // Brings the retained styles up to date for the changes and rebuilds the
    // boxes they change. Returns false when a change needs every box built.
    private bool RestyleFrame(Document document, IReadOnlyList<StyleChange> changes, IReadOnlyList<LayoutMutation> mutations,
        CascadeCache styles, double? nowMs, bool imagesChanged)
    {
        if (document.DocumentElement is not { } documentElement)
        {
            return false;
        }

        ResetRecount();
        _style.PrecomputeTree(documentElement, styles);

        // Per element, the first style its boxes can still hold and the
        // strongest change since.
        var restyled = new Dictionary<Element, (ComputedStyle Before, PropertyChange Change)>();
        foreach (var entry in styles.TakeRestyled())
        {
            if (entry.Element.IsConnected)
            {
                restyled[entry.Element] = restyled.TryGetValue(entry.Element, out var seen)
                    ? (seen.Before, seen.Change > entry.Change ? seen.Change : entry.Change)
                    : (entry.Before, entry.Change);
            }
        }

        var roots = new HashSet<Element>();
        var spliceParents = new HashSet<Element>();
        var paintOnly = new List<PaintDamage>();
        var moved = false;
        _framePaintOnly = null;
        _svgChanges.Clear();

        // Attributes the boxes read, control values, form state and custom
        // element state reach the boxes without a restyle. An html root
        // element's box reads none of them, only its style, which the restyle covers.
        foreach (var mutation in mutations)
        {
            if (mutation.Kind is LayoutChangeKind.TopLayerChanged)
            {
                return false;
            }

            if (mutation is { Kind: LayoutChangeKind.LayoutRelevantAttr, Target: Element target } && target.IsConnected
                && !(ReferenceEquals(target, documentElement) && target.Namespace == Element.HtmlNamespace))
            {
                if (SvgContentOf(target) is { } outer)
                {
                    SvgChanged(outer, target, childList: false);
                }
                else
                {
                    roots.Add(target);
                }
            }
        }

        if (imagesChanged)
        {
            // Inline SVG images share the outer SVG's box and have no entry in the box map.
            foreach (var image in document.GetElementsByTagName("image"))
            {
                if (SvgContentOf(image) is { } outer)
                {
                    SvgChanged(outer, image, childList: false);
                }
            }

            foreach (var (element, box) in _elementMap)
            {
                if (element.IsConnected && ImageChanged(element, box))
                {
                    roots.Add(element);
                }
            }
        }

        // The restyle covers what changed rules do to element styles, whatever the rules are. What they do to
        // pseudo-element styles and counter styles shows only in the boxes built from them.
        if (_frameRules is { } rules && !_style.HasRuleInputs(rules))
        {
            foreach (var (element, box) in _elementMap)
            {
                if (element.IsConnected && HoldsRuleDerivedBoxes(element, box))
                {
                    roots.Add(element);
                }
            }
        }

        // Boxes of animated elements hold values composed at a frame time, so
        // they are composed again at this one, and once more after they stop.
        if (nowMs is not null)
        {
            foreach (var animated in _frameAnimated.Concat(_style.AnimationEngine.ActiveElements).Concat(_style.TransitionEngine.ActiveElements))
            {
                if (!animated.IsConnected)
                {
                    continue;
                }

                if (SvgContentOf(animated) is { } outer)
                {
                    SvgChanged(outer, animated, childList: false);
                }
                else
                {
                    roots.Add(animated);
                }
            }
        }

        foreach (var change in changes)
        {
            Node? parent = change switch
            {
                ChildInsertedChange inserted => inserted.Parent,
                ChildRemovedChange removed => removed.Parent,
                TextChange text => text.Text.ParentNode,
                FlatTreeChange flat => flat.Host,
                _ => null,
            };
            switch (parent)
            {
                case null:
                    break;
                case Element element when change is not FlatTreeChange && OutermostSvg(element) is { } outer:
                    SvgChanged(outer, element, childList: true);
                    break;
                case Element element when change is FlatTreeChange:
                    roots.Add(element);
                    break;
                case Element element:
                    spliceParents.Add(element);
                    break;
                case ShadowRoot shadow:
                    roots.Add(shadow.Host);
                    break;
                default:
                    return false;
            }
        }

        foreach (var (element, _) in restyled)
        {
            if (OutermostSvg(element) is { } outer)
            {
                SvgChanged(outer, element, childList: false);
            }
        }

        foreach (var (element, (before, change)) in restyled)
        {
            if (SvgContentOf(element) is not null)
            {
                continue;
            }

            // An element that matched again with an equal style changes boxes
            // only through its pseudo-elements.
            var rematchedOnly = change == PropertyChange.BoxTree && styles.TryGet(element, out var now) && ReferenceEquals(before, now);
            // A display: contents box is absent from the map, even if it
            // generated pseudo-elements that no longer match a rule.
            if (change == PropertyChange.BoxTree && (!rematchedOnly
                || before.Get(PropertyId.Display) is CssKeyword { Name: "contents" } || MayGenerate(element)))
            {
                roots.Add(element);
            }
        }

        foreach (var (element, (before, change)) in restyled)
        {
            if (SvgContentOf(element) is not null || roots.Contains(element) || HasAncestorIn(element, roots))
            {
                continue;
            }

            if (styles.TryGet(element, out var kept) && ReferenceEquals(before, kept))
            {
                continue;
            }

            // Below BoxTree, display holds, so an element display: none hides had no boxes and still has none.
            if (change != PropertyChange.BoxTree && IsHidden(element, styles, ownStyleKept: true))
            {
                continue;
            }

            if (!(styles.TryGet(element, out var after) && TrySwapStyle(element, before, after, change, nowMs)))
            {
                roots.Add(element);
            }
            else if (change == PropertyChange.Layout)
            {
                moved = true;
            }
            else if (change == PropertyChange.Paint)
            {
                paintOnly.Add(new PaintDamage(_elementMap[element], before));
            }
        }

        if (!UpdateSvgs(roots, paintOnly, styles, nowMs))
        {
            return false;
        }

        foreach (var root in roots)
        {
            if (!root.IsConnected || HasAncestorIn(root, roots) || IsHidden(root, styles, ownStyleKept: false))
            {
                continue;
            }

            moved = true;
            if (MappedAncestorOrSelf(root) is not { } element || !RebuildWithin(element, styles, restyle: false, nowMs))
            {
                return false;
            }
        }

        foreach (var parent in spliceParents)
        {
            if (!parent.IsConnected || roots.Contains(parent) || HasAncestorIn(parent, roots) || IsHidden(parent, styles, ownStyleKept: true))
            {
                continue;
            }

            moved = true;
            if (!_elementMap.ContainsKey(parent))
            {
                if (MappedAncestorOrSelf(parent) is not { } holder || !RebuildWithin(holder, styles, restyle: false, nowMs))
                {
                    return false;
                }

                continue;
            }

            if (!SpliceChildren(parent, nowMs, styles))
            {
                return false;
            }
        }

        moved |= _needsRecount && _countersInUse;
        _framePaintOnly = moved ? null : paintOnly;
        return RecountIfNeeded(nowMs);
    }

    // Whether the box of an image, frame, video poster or image list marker holds another result than the
    // image resolver returns now. Other boxes read no image.
    private bool ImageChanged(Element element, Box.Box box)
    {
        if (HoldsContentImage(box))
        {
            return true;
        }
        if (BoxTreeBuilder.ReplacedTag(element) is "img" or "object" or "iframe" or "video")
        {
            var held = (box as ImageBox)?.Source;
            if (_images.TryResolve(element, out var image))
            {
                return !ReferenceEquals(image.Source, held);
            }

            // An image that may still load has an empty box; one that will not may show its alt text instead.
            return held is not null
                || (element.LocalName == "img" && box is ImageBox != (HtmlImageElements.HasRequests(element) && !HtmlImageElements.IsBroken(element)));
        }

        return box.Style is { } style
            && style.Get(PropertyId.ListStyleImage) is not CssKeyword { Name: "none" }
            && style.Get(PropertyId.Display) is { } display
            && display.ToString().Contains("list-item", StringComparison.Ordinal);
    }

    // A generated image has no DOM element. Invalidate its originating
    // element when the image resolver changes, even through anonymous boxes.
    private static bool HoldsContentImage(Box.Box box)
    {
        if (box is ImageBox { ContentImage: not null })
        {
            return true;
        }
        foreach (var child in box.Children)
        {
            if (child.Element is null && HoldsContentImage(child))
            {
                return true;
            }
        }
        return false;
    }

    // A box built from a rule no element style shows: generated content, a marker, a first letter, a form
    // control's label or placeholder, or a top-layer element and its backdrop.
    private static bool HoldsRuleDerivedBoxes(Element element, Box.Box box)
    {
        if (box.FirstTextRules is not null || box.InTopLayer || element.LocalName == "input" || BoxTreeBuilder.ReplacesControlChildren(element))
        {
            return true;
        }

        foreach (var child in box.Children)
        {
            if (IsGenerated(child) || (child.Kind == BoxKind.AnonymousBlock && child.Children.Any(IsGenerated)))
            {
                return true;
            }
        }

        return false;

        static bool IsGenerated(Box.Box box) => box.GeneratedFor is not null || box is MarkerBox;
    }

    private const string SvgNamespace = "http://www.w3.org/2000/svg";

    // The content of an inline svg has no boxes: its outermost svg's box draws
    // it, so changes inside it update that drawing in place. Keyed by that svg.
    private readonly Dictionary<Element, (HashSet<Element> Changed, HashSet<Element> ChildLists)> _svgChanges =
        new(ReferenceEqualityComparer.Instance);

    private void SvgChanged(Element outer, Element element, bool childList)
    {
        if (!_svgChanges.TryGetValue(outer, out var change))
        {
            change = (new HashSet<Element>(ReferenceEqualityComparer.Instance), new HashSet<Element>(ReferenceEqualityComparer.Instance));
            _svgChanges[outer] = change;
        }

        (childList ? change.ChildLists : change.Changed).Add(element);
    }

    // Updates the svgs TryReconcile and MarkAnimations collected; one whose
    // size may change is built again.
    private bool UpdateReconciledSvgs(double? nowMs)
    {
        if (_svgChanges.Count == 0)
        {
            return true;
        }

        var rebuild = new HashSet<Element>(_relaidNow, ReferenceEqualityComparer.Instance);
        var update = UpdateSvgs(rebuild, paintOnly: null, new CascadeCache(), nowMs);
        _svgChanges.Clear();
        if (!update)
        {
            return false;
        }

        foreach (var svg in rebuild)
        {
            if (_relaidNow.Add(svg) && !MarkAnimated(svg, nowMs))
            {
                return false;
            }
        }

        return true;
    }

    // Each changed inline svg takes its changes in place. One whose size may
    // change has its box built again, and every svg whose drawing changed,
    // including those that draw from another's resources, repaints.
    private bool UpdateSvgs(HashSet<Element> roots, List<PaintDamage>? paintOnly, CascadeCache styles, double? nowMs)
    {
        _svgFrameStyles.Clear();
        foreach (var (outer, (changed, childLists)) in _svgChanges)
        {
            if (!outer.IsConnected || roots.Contains(outer) || HasAncestorIn(outer, roots))
            {
                continue;
            }

            Size? content = _elementMap.TryGetValue(outer, out var box) && box is ImageBox image
                ? new Size(
                    Math.Max(0, image.Frame.Width - image.Border.Left - image.Border.Right - image.Padding.Left - image.Padding.Right),
                    Math.Max(0, image.Frame.Height - image.Border.Top - image.Border.Bottom - image.Padding.Top - image.Padding.Bottom))
                : null;
            switch (_images.UpdateInlineSvg(outer, changed, childLists, element => FrameStyle(element, styles, nowMs), content))
            {
                case InlineSvgUpdate.Rebuild when _elementMap.ContainsKey(outer):
                    roots.Add(outer);
                    break;
                case InlineSvgUpdate.Rebuild:
                    break;
                case InlineSvgUpdate.Repaint { Damage: var damage }:
                    foreach (var (svg, region) in damage)
                    {
                        if (paintOnly is not null && _elementMap.TryGetValue(svg, out var damaged) && damaged.Style is { } style)
                        {
                            paintOnly.Add(new PaintDamage(damaged, style)
                            {
                                Within = region is { } r
                                    ? new Rect(r.X + damaged.Border.Left + damaged.Padding.Left, r.Y + damaged.Border.Top + damaged.Padding.Top,
                                        r.Width, r.Height)
                                    : null,
                            });
                        }
                    }

                    break;
                default:
                    return false;
            }
        }

        return true;
    }

    // The styles UpdateSvgs computed for this frame, which the children inherit from.
    private readonly Dictionary<Element, ComputedStyle> _svgFrameStyles = new(ReferenceEqualityComparer.Instance);

    // The style a box built at this frame takes: the cascade, with animations
    // at nowMs over the parent's frame style, as BoxTreeBuilder composes it.
    private ComputedStyle FrameStyle(Element element, CascadeCache styles, double? nowMs)
    {
        if (nowMs is not { } t)
        {
            return _style.Compute(element, context: null, styles);
        }

        if (_svgFrameStyles.TryGetValue(element, out var known))
        {
            return known;
        }

        ComputedStyle? parentFrame = null;
        if (FlatTree.InheritanceParent(element) is { } parent)
        {
            parentFrame = parent.Namespace == SvgNamespace
                ? FrameStyle(parent, styles, nowMs)
                : _elementMap.TryGetValue(parent, out var parentBox) ? parentBox.Style : null;
        }

        RootFontFrame? rootFrame = null;
        if (element.OwnerDocument?.DocumentElement is { } root && _elementMap.TryGetValue(root, out var rootBox)
            && rootBox.Style is { } rootStyle && StyleEngine.FontDiffers(rootStyle, _style.Compute(root, context: null, styles)))
        {
            rootFrame = StyleEngine.RootFontOf(rootStyle);
        }

        var frame = _style.ComputeWithAnimations(element, t, context: null, styles, parentFrame, rootFrame);
        _svgFrameStyles[element] = frame;
        return frame;
    }

    // The outermost svg element at or above the element, or null outside svg.
    private static Element? OutermostSvg(Element element)
    {
        Element? svg = null;
        for (Element? current = element; current is { Namespace: SvgNamespace }; current = current.ParentElement)
        {
            if (current.LocalName == "svg")
            {
                svg = current;
            }
        }

        return svg;
    }

    // The outermost svg whose drawing holds the element, when the element is
    // inside it and so has no box of its own; null for the svg itself.
    private static Element? SvgContentOf(Element element)
        => OutermostSvg(element) is { } outer && !ReferenceEquals(outer, element) ? outer : null;

    // Puts the element's new style on the boxes its build made from the old
    // one, and lays them out again when the change can move them. Returns
    // false when the boxes took a derived style, hold generated content or
    // animate, so they must be built again.
    private bool TrySwapStyle(Element element, ComputedStyle before, ComputedStyle after, PropertyChange change, double? nowMs)
    {
        if (Scroll.ViewportOverflowPropagation.CanChangeSource(element)
            && (!before.SameValue(PropertyId.WritingMode, after) || !before.SameValue(PropertyId.Direction, after)))
        {
            return false;
        }

        // A change below BoxTree keeps overflow, display and containment, so it keeps what
        // reaches the viewport, and the source keeps its used style.
        var holds = UsedStyle(element, before);
        var used = UsedStyle(element, after);
        if (change == PropertyChange.BoxTree
            || !_elementMap.TryGetValue(element, out var box)
            || !ReferenceEquals(box.Style, holds)
            || box.Kind is not (BoxKind.BlockContainer or BoxKind.Inline)
            || box.IsInlineSplitPiece
            || !IsAttached(box)
            || MayGenerate(element)
            || (nowMs is not null && (Moves(before) || Moves(after) || _style.TransitionEngine.HasActiveTransition(element)
                || _style.AnimationEngine.ActiveElements.Contains(element))))
        {
            return false;
        }

        // The element's text boxes share its style and its anonymous boxes
        // inherit from it; its generated boxes inherit from it too, so they
        // are built again.
        var replacements = new Dictionary<ComputedStyle, ComputedStyle>(ReferenceEqualityComparer.Instance) { [holds] = used };
        ComputedStyle? anonymous = null;
        var swaps = new List<(Box.Box Box, ComputedStyle Style)>();
        var walk = new Stack<Box.Box>();
        walk.Push(box);
        while (walk.TryPop(out var current))
        {
            foreach (var child in current.Children)
            {
                if (child.GeneratedFor is not null)
                {
                    return false;
                }

                // A backdrop inherits from no element; its top-layer element's rebuild replaces it.
                if (child.Element is not null || child.BackdropOf is not null || child.Style is not { } held)
                {
                    continue;
                }

                if (child is MarkerBox marker)
                {
                    if (MarkerStyleAfter(element, marker, used, change) is not { } markerStyle)
                    {
                        return false;
                    }

                    replacements[held] = markerStyle;
                }

                if (!replacements.TryGetValue(held, out var replacement))
                {
                    if (child.Kind != BoxKind.AnonymousBlock)
                    {
                        return false;
                    }

                    replacement = anonymous ??= used.ForAnonymousChild();
                    replacements[held] = replacement;
                }

                swaps.Add((child, replacement));
                walk.Push(child);
            }
        }

        box.Style = used;
        box.Hints = Compositor.StackingContextResolver.Resolve(box, used);
        foreach (var (child, style) in swaps)
        {
            child.Style = style;
            if (change == PropertyChange.Layout)
            {
                if (child is TextBox text)
                {
                    text.Fragments.Clear();
                }

                MarkDirtyPath(child);
            }
        }

        if (change == PropertyChange.Layout)
        {
            MarkDirtyPath(box);
        }

        return true;
    }

    // The style the element's box holds for its computed style.
    private ComputedStyle UsedStyle(Element element, ComputedStyle style)
        => _root is { OverflowPropagation: var propagation } ? propagation.UsedStyle(element, style) : style;

    // The root box holds what reaches the viewport. A rebuild that changes it, such as a
    // restyle of the body's overflow, display or containment, needs a full build.
    private bool KeepsOverflowPropagation(BoxTreeBuilder builder, Element element, CascadeCache styles)
        => !Scroll.ViewportOverflowPropagation.CanChangeSource(element)
           || (_root is { OverflowPropagation: var kept } && element.OwnerDocument?.DocumentElement is { } root
               && builder.Propagation(root, styles) == kept);

    private static readonly Css.Selectors.PseudoElement[] s_boxPseudoElements =
    [
        Css.Selectors.PseudoElement.Before, Css.Selectors.PseudoElement.After, Css.Selectors.PseudoElement.Marker,
        Css.Selectors.PseudoElement.FirstLine, Css.Selectors.PseudoElement.FirstLetter,
    ];

    // Whether the element has generated boxes, or an author rule can give it
    // one now. Generated boxes inherit from the element.
    private bool MayGenerate(Element element)
    {
        if (_elementMap.TryGetValue(element, out var box))
        {
            if (box.FirstTextRules is not null)
            {
                return true;
            }

            foreach (var child in box.Children)
            {
                if (child.GeneratedFor is not null || (child.Kind == BoxKind.AnonymousBlock && child.Children.Any(c => c.GeneratedFor is not null)))
                {
                    return true;
                }
            }
        }

        foreach (var pseudo in s_boxPseudoElements)
        {
            // A ::before or ::after rule without content, such as a box-sizing reset, creates no box.
            var creates = pseudo is Css.Selectors.PseudoElement.Before or Css.Selectors.PseudoElement.After
                ? _style.HasAuthorPseudoContentRule(element, pseudo)
                : _style.HasAuthorPseudoElementRule(element, pseudo);
            if (creates)
            {
                return true;
            }
        }

        return false;
    }

    // The list item's marker style for its new style, as a build computes it,
    // or null when it changes the marker more than the item's change allows.
    private ComputedStyle? MarkerStyleAfter(Element element, MarkerBox marker, ComputedStyle after, PropertyChange change)
    {
        if (marker.Style is not { } before || marker.Content is MarkerContent.Sequence
            || (marker.Position == MarkerPosition.Inside && marker.Content is not MarkerContent.Text))
        {
            return null;
        }

        var markerStyle = _style.Compositor.SamplePseudoElement(
            element, Css.Selectors.PseudoElement.Marker, _style.ComputeMarkerPseudoElement(element, after));
        foreach (var property in PropertyRegistry.All)
        {
            if (!Equals(before.Get(property), markerStyle.Get(property)) && PropertyRegistry.ChangeOf(property) > change)
            {
                return null;
            }
        }

        return markerStyle;
    }

    // Whether the style declares an animation or a timed transition, which a
    // build starts by composing the style at the frame time.
    private static bool Moves(ComputedStyle style)
        => style.GetPropertyValue("animation-name") != "none"
            || style.GetPropertyValue("transition-duration") is not ("0s" or "");

    // Rebuilds the box subtree of each element whose subtree the changes can
    // restyle. Returns false when a change can restyle more than subtrees or
    // a subtree cannot be rebuilt in place. A change under a node that has
    // since left the document is covered by that node's removal.
    private bool RestyleChanged(IReadOnlyList<StyleChange> changes, List<Element> ruleChangeRoots, CascadeCache styles)
    {
        if (changes.Count == 0 && ruleChangeRoots.Count == 0)
        {
            return true;
        }

        HashSet<Node>? changedChildren = null;
        foreach (var change in changes)
        {
            switch (change)
            {
                case ChildInsertedChange inserted:
                    (changedChildren ??= []).Add(inserted.Child);
                    break;
                case TextChange text:
                    (changedChildren ??= []).Add(text.Text);
                    break;
            }
        }

        var roots = new List<Node>(ruleChangeRoots);
        // Roots whose own style the changes keep.
        var keptRoots = new List<Node>();
        foreach (var change in changes)
        {
            switch (change)
            {
                case InlineStyleChange write:
                    if (_style.ReferencedAttributeNames.Contains("style"))
                    {
                        return false;
                    }

                    roots.Add(write.Element);
                    break;

                case AttributeChange write:
                    if (!AddReachRoot(roots, write.Element, _style.AttributeChangeReach(write.Element, write.Name, write.OldValue)))
                    {
                        return false;
                    }

                    break;

                // Selectors match in the node tree, so only the host's flat
                // tree restyles.
                case FlatTreeChange flat:
                    roots.Add(flat.Host);
                    break;

                case CustomElementStateChange state:
                    if (!AddReachRoot(roots, state.Element, _style.DefinedChangeReach()))
                    {
                        return false;
                    }

                    break;

                case StatePseudoClassChange pseudo:
                    if (!AddReachRoot(roots, pseudo.Element, _style.StatePseudoClassChangeReach(pseudo.PseudoClass)))
                    {
                        return false;
                    }

                    break;

                case ChildInsertedChange inserted:
                    if (!AddChildListRoot(roots, keptRoots, inserted.Parent, inserted.Child, changedChildren))
                    {
                        return false;
                    }

                    break;

                case ChildRemovedChange removed:
                    if (!AddChildListRoot(roots, keptRoots, removed.Parent, removed.Child, changedChildren))
                    {
                        return false;
                    }

                    break;

                case TextChange { Text: var text, WasEmpty: var wasEmpty }:
                    if (text.ParentNode is { } holder)
                    {
                        var emptinessChanged = _style.UsesEmpty && wasEmpty != (text.Data.Length == 0);
                        if (emptinessChanged)
                        {
                            roots.Add(holder.ParentNode ?? holder);
                        }
                        else
                        {
                            keptRoots.Add(holder);
                        }
                    }

                    break;

                default:
                    return false;
            }
        }

        return RebuildRoots(roots, keptRoots, styles);
    }

    private static bool AddReachRoot(List<Node> roots, Element element, StyleChangeReach reach)
    {
        switch (reach)
        {
            case StyleChangeReach.Subtree:
                roots.Add(element);
                return true;
            case StyleChangeReach.None:
                return true;
            case StyleChangeReach.ParentSubtree:
                if (element.ParentNode is { } parent)
                {
                    roots.Add(parent);
                }

                return true;
            default:
                return false;
        }
    }

    private bool AddChildListRoot(List<Node> roots, List<Node> keptRoots, Node parent, Node child, HashSet<Node>? changedChildren)
    {
        var reach = _style.ChildListChangeReach(parent, child);
        if (reach == StyleChangeReach.Document)
        {
            return false;
        }

        // A :has(> X) match or :empty on the parent decides its own style and,
        // through sibling combinators, its siblings'.
        var parentMatchChanges = reach == StyleChangeReach.ParentSubtree
            || (_style.UsesEmpty && !HasUnchangedContent(parent, changedChildren));
        if (parentMatchChanges)
        {
            roots.Add(Up(parent) ?? parent);
        }
        else
        {
            keptRoots.Add(parent);
        }

        return true;
    }

    // True when the node keeps a child that makes it non-empty both before
    // and after the changes.
    private static bool HasUnchangedContent(Node node, HashSet<Node>? changedChildren)
    {
        for (var child = node.FirstChild; child is not null; child = child.NextSibling)
        {
            if (changedChildren?.Contains(child) == true)
            {
                continue;
            }

            if (child is Element || (child is Starling.Dom.Text text && text.Data.Length != 0))
            {
                return true;
            }
        }

        return false;
    }

    private bool RebuildRoots(List<Node> roots, List<Node> keptRoots, CascadeCache styles)
    {
        var elements = new HashSet<Element>();
        foreach (var root in roots.Concat(keptRoots))
        {
            if (!root.IsConnected || IsHidden(root, styles, ownStyleKept: keptRoots.Contains(root)))
            {
                continue;
            }

            if (MappedAncestorOrSelf(root) is not { } element)
            {
                return false;
            }

            elements.Add(element);
        }

        foreach (var element in elements)
        {
            if (!HasAncestorIn(element, elements) && !RebuildWithin(element, styles, restyle: true, _style.AnimationEngine.NowMs))
            {
                return false;
            }
        }

        return true;
    }

    // True when the retained style of an ancestor, or of the node when the
    // changes keep its style, has display: none. Either nothing at or below
    // the node renders, or that style is stale because the element lies in a
    // restyled subtree, whose rebuild covers the node.
    private bool IsHidden(Node node, CascadeCache styles, bool ownStyleKept)
    {
        for (var n = ownStyleKept ? node : Up(node); n is not null; n = Up(n))
        {
            if (n is Element ancestor
                && styles.TryGet(ancestor, out var style)
                && style.Get(PropertyId.Display) is CssKeyword { Name: var display }
                && display.Equals("none", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    // A level change or split re-buckets the parent's children, so a refused
    // rebuild retries at the nearest ancestors with boxes before the caller
    // rebuilds the document. The styles outside the rebuilt subtree stay valid
    // in the retained cache, since the changes restyle only that subtree.
    private bool RebuildWithin(Element element, CascadeCache styles, bool restyle, double? nowMs)
    {
        const int MaxAncestorRetries = 3;
        if (restyle)
        {
            styles.ClearShared();
        }

        for (var attempt = 0; attempt <= MaxAncestorRetries; attempt++)
        {
            if (restyle)
            {
                QueryContainers.RemoveSubtree(styles, element);
            }

            if (RebuildAndSplice(element, nowMs, styles))
            {
                return true;
            }

            if (Up(element) is not { } up || MappedAncestorOrSelf(up) is not { } ancestor)
            {
                return false;
            }

            element = ancestor;
        }

        return false;
    }

    // The nearest element at or above the node that has a box. Its rebuild
    // covers the node's subtree, wherever display: contents or none puts it.
    private Element? MappedAncestorOrSelf(Node node)
    {
        for (Node? n = node; n is not null; n = Up(n))
        {
            if (n is Element element && _elementMap.ContainsKey(element))
            {
                return element;
            }
        }

        return null;
    }

    private bool HasAncestorIn(Element element, HashSet<Element> elements)
    {
        for (var n = Up(element); n is not null; n = Up(n))
        {
            if (n is Element ancestor && elements.Contains(ancestor))
            {
                return true;
            }
        }

        return false;
    }

    // The node whose boxes hold the node's boxes: a top-layer element's box is a child of the root's.
    private static Node? Up(Node node)
        => node is Element element && !ReferenceEquals(element, element.OwnerDocument?.DocumentElement)
            && BoxTreeBuilder.IsInTopLayer(element)
            ? element.OwnerDocument!.DocumentElement
            : node.ParentNode ?? (node as ShadowRoot)?.Host;

    /// <summary>What the last <see cref="LayoutForScript"/> built its tree with.</summary>
    private sealed record ScriptBuild(
        StyleEngine.RuleInputs Inputs,
        Dictionary<Element, QueryContainer> ContainerSizes,
        Func<Element, QueryContainer?>? ContainerLookup,
        ITextMeasurer Measurer,
        int ImageVersion)
    {
        /// <summary>The style change log drain count after that layout.</summary>
        public required int Drains { get; init; }

        public required (int Version, double? TimeMs) Animations { get; init; }

        /// <summary>The computed styles the tree holds, which a restyle
        /// updates in place.</summary>
        public required CascadeCache Styles { get; init; }

        /// <summary>The hover, focus, active and target state the tree was
        /// styled under.</summary>
        public required Starling.Css.Selectors.SelectorMatchContext? Interaction { get; init; }

        /// <summary>The top layer the tree was built with. The style change log does not record its
        /// changes.</summary>
        public required Element[] TopLayer { get; init; }

        public bool Holds(StyleEngine style, ITextMeasurer measurer, IImageResolver images)
            => ReferenceEquals(measurer, Measurer)
                && style.AnimationEngine.ScriptChangeVersion == Animations.Version
                && images.Version == ImageVersion
                && ReferenceEquals(style.ContainerSizeLookup, ContainerLookup)
                && StyleEngine.SameInteractionState(style.InteractionContext, Interaction)
                && style.HasRuleInputs(Inputs);
    }

    // The clock alone can move a client rect without moving a layout box. Keep the
    // box tree, but give geometry reads and the next paint the new frame's styles.
    private bool TryUpdateScriptAnimations(CascadeCache styles, double nowMs, CancellationToken abort)
    {
        abort.ThrowIfCancellationRequested();
        var document = _style.AnimationEngine.Document;
        var version = document.ChangeVersion;

        // Compose can register effects. Never walk a live target index across it.
        _animatedNow.Clear();
        _animatedNow.UnionWith(document.Targets);
        _transformMoved.Clear();
        foreach (var element in _animatedNow)
        {
            var animations = document.AnimationsTargeting(element);
            if (animations.All(static animation => !animation.Pending && animation.PlayState == AnimationPlayState.Paused))
            {
                continue;
            }

            if (!_elementMap.TryGetValue(element, out var box) || box.Element != element || box.IsInlineSplitPiece
                || !IsAttached(box) || box.Style is not { } before || !styles.TryGet(element, out var cascade)
                || box.FirstTextRules is not null || box is TextBox)
            {
                return false;
            }

            // A parent's frame can supply values missing from the static cascade.
            for (var parent = FlatTree.InheritanceParent(element); parent is not null; parent = FlatTree.InheritanceParent(parent))
            {
                if (_animatedNow.Contains(parent))
                {
                    return false;
                }
            }

            var moves = false;
            foreach (var animation in animations)
            {
                if (animation is CssTransition || animation.Effect is not KeyframeEffect { PseudoElement: null } effect)
                {
                    return false;
                }

                foreach (var property in effect.TargetProperties())
                {
                    if (property is not AnimatedProperty.Standard { Id: var id } || (id != PropertyId.Opacity && !MovesBox(id)))
                    {
                        return false;
                    }

                    // Inheritance follows the flat tree, even across anonymous boxes.
                    foreach (var child in FlatTree.Children(element))
                    {
                        if (child is Element descendant && (!_elementMap.TryGetValue(descendant, out var mapped)
                            || mapped.Style is not { } style || style.SameValue(id, before)))
                        {
                            return false;
                        }
                    }

                    moves |= MovesBox(id);
                }
            }

            var frame = UsedStyle(element, _style.Compositor.Compose(element, cascade, nowMs));
            if (document.ChangeVersion != version
                || PositionLayout.ContainsFixedDescendants(box, frame) != PositionLayout.ContainsFixedDescendants(box, before))
            {
                return false;
            }

            foreach (var child in box.Children)
            {
                if (child.GeneratedFor is not null || child.Kind == BoxKind.AnonymousBlock || child is MarkerBox)
                {
                    return false;
                }

                if (child is TextBox && ReferenceEquals(child.Style, before))
                {
                    child.Style = frame;
                }
            }

            box.Style = frame;
            box.Hints = Compositor.StackingContextResolver.Resolve(box, frame, isRoot: box == _root);
            if (moves)
            {
                _transformMoved.Add(box);
            }
        }

        if (_transformMoved.Count != 0 && ScrollState is { } scroll)
        {
            Scroll.ScrollOverflowMeasurer.MeasureMoved(_root!, _viewport, scroll, _transformMoved, Compositor.TransformInputs.LayoutStyles, _transformContainers);
            scroll.ClampAllEntries();
        }

        StackingVersion++;
        return true;
    }

    /// <summary>Full post-layout scroll measurement + offset re-clamp — see
    /// <see cref="ScrollState"/>. Distrusts and rewrites the per-box extent
    /// caches, so it is the path that (re)establishes cache coherence. No-op
    /// without a store.</summary>
    private void MeasureScroll(Scroll.ScrollStateStore? scroll, Size viewport)
    {
        if (scroll is null)
        {
            return;
        }

        Scroll.ScrollOverflowMeasurer.Measure(_root!, viewport, scroll);
        scroll.ReconcileAfterLayout();
    }

    /// <summary>
    /// Scoped post-layout scroll measurement for an incremental relayout: the
    /// document extent reconciles from the per-box extent caches (only relaid
    /// chains recompute), and only the scroll containers the pass actually
    /// re-laid — the sink <c>BlockLayout.NoteRelaid</c> filled — re-record
    /// their geometry. An untouched scroller's entry is left exactly as the
    /// last pass measured it, which is still exact: a subtree the pass neither
    /// laid nor moved measures the same. This is what keeps a per-frame
    /// animation tick from paying the full O(n) measure walk every frame.
    /// </summary>
    private void MeasureScrollScoped(Scroll.ScrollStateStore scroll, Size viewport)
    {
        Scroll.ScrollOverflowMeasurer.MeasureScoped(_root!, viewport, scroll, _relaidScrollers);
        _relaidScrollers.Clear(); // queue flags were cleared box-by-box above

        // The relaid queue cannot vouch for every entry. Audit each one
        // against the live tree: drop entries whose element left the tree or
        // stopped producing a scroll container (the scoped equivalent of the
        // full path's generation drop), and re-measure scrollers the stamp
        // seams cannot see (inline-formatting content re-lays without
        // stamping). Entry counts are small — the page's scroller count.
        scroll.CollectEntryElements(_scrollEntryScratch);
        // A newly inserted inline scroller has neither a block stamp nor an old store entry.
        foreach (var candidate in _builtScrollers)
        {
            if (!scroll.TryGet(candidate, out _))
            {
                _scrollEntryScratch.Add(candidate);
            }
        }
        _builtScrollers.Clear();
        foreach (var el in _scrollEntryScratch)
        {
            if (!_elementMap.TryGetValue(el, out var box)
                || !IsAttached(box)
                || (Scroll.ScrollOverflowMeasurer.Classify(box) & Scroll.ScrollBoxFlags.ScrollContainer) == 0)
            {
                scroll.RemoveEntry(el);
            }
            else if (!Scroll.ScrollOverflowMeasurer.IsStampReachable(box))
            {
                Scroll.ScrollOverflowMeasurer.MeasureContainerUncached(box, scroll);
            }
        }

        scroll.ClampAllEntries();
    }

    // A box an animation frame did not build again keeps the style it was
    // built with, so its frame transform reaches the scrollable overflow
    // [CSS Overflow 3 §2.2] only through the compositor's sample.
    private void MeasureAnimatedTransforms(Scroll.ScrollStateStore? scroll, Size viewport, double? nowMs)
    {
        if (scroll is null || nowMs is null)
        {
            return;
        }

        _transformAnimated.Clear();
        _style.Compositor.AddElementsAnimating(MovesBox, _transformAnimated);
        _transformMoved.Clear();
        foreach (var element in _transformAnimated)
        {
            if (_elementMap.TryGetValue(element, out var box) && IsAttached(box))
            {
                _transformMoved.Add(box);
            }
        }

        if (_transformMoved.Count == 0)
        {
            return;
        }

        _frameTransforms ??= new Compositor.TransformInputs(FrameStyle, null);
        Scroll.ScrollOverflowMeasurer.MeasureMoved(_root!, viewport, scroll, _transformMoved, _frameTransforms, _transformContainers);
        scroll.ClampAllEntries();
    }

    internal static bool MovesBox(PropertyId property)
        => property is PropertyId.Transform or PropertyId.Translate or PropertyId.Rotate or PropertyId.Scale
            or PropertyId.TransformOrigin or PropertyId.TransformBox or PropertyId.Perspective or PropertyId.PerspectiveOrigin;

    private ComputedStyle? FrameStyle(Box.Box box)
        => box is { Element: { } element, Style: { } style } ? _style.Compositor.Sample(element, style) : box.Style;

    /// <summary>True when <paramref name="box"/> still hangs off the retained
    /// root. Detached subtrees keep their parent pointers into the old slot,
    /// so the splice points null the replaced box's parent (see
    /// <see cref="RebuildAndSplice"/>) to make this check sound.</summary>
    private bool IsAttached(Box.Box box)
    {
        for (Box.Box? b = box; b is not null; b = b.Parent)
        {
            if (ReferenceEquals(b, _root))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Clear the relaid-scroller queue and its per-box flags. Runs at
    /// the top of every pass so an aborted pass cannot leave a box marked
    /// queued forever (which would silently skip its future re-measures).</summary>
    private void ResetScrollQueue()
    {
        _builtScrollers.Clear();
        foreach (var b in _relaidScrollers)
        {
            b.ScrollMeasureQueued = false;
        }

        _relaidScrollers.Clear();
    }

    /// <summary>
    /// Dual-run check (plan §2g): rebuild <paramref name="document"/> from
    /// scratch the always-correct way and compare it to the just-produced
    /// incremental tree, logging the first geometry divergence. This is how a
    /// stale-but-plausible reuse — the worst incremental-layout failure — is
    /// caught before it reaches a user.
    /// </summary>
    private void Verify(Document document, Size viewport, ITextMeasurer measurer, double? nowMs, CancellationToken abort)
    {
        using var _ = StarlingTelemetry.Span("layout", "incremental.verify");
        var reference = new BoxTreeBuilder(_style, _images, nowMs).Build(document, new CascadeCache());
        var block = new BlockLayout(measurer, viewport, _style.HasFirstLetterRules || _style.HasFirstLineRules, abort, incremental: false);
        block.Layout(reference);
        // Same sticky mode as the produced tree: with a store attached, sticky
        // frames stay natural on both sides (the reference pass re-records
        // identical constraints, a harmless overwrite); without one, both
        // sides apply the clamped-relative fallback.
        new PositionLayout(block, viewport, ScrollState, _style).LayoutPositioned(reference);

        var divergence = Verification.LayoutVerifier.FindFirstDivergence(_root!, reference);
        if (divergence is { } d)
        {
            StarlingTelemetry.Counter("layout.incremental.divergent", 1);
            LayoutSessionLog.IncrementalDivergence(_log, d.ToString());
        }
        else
        {
            StarlingTelemetry.Counter("layout.incremental.verify_ok", 1);
        }
    }

    // Returns the styles the build computed. The session keeps them only for script layout reuse,
    // so a render's build does not hold the elements of its tree after they leave the document.
    private CascadeCache FullBuild(Document document, Size viewport, ITextMeasurer measurer, double? nowMs, CancellationToken abort)
    {
        _viewport = viewport;
        _frameStyles = null;
        CascadeCache? builtStyles = null;
        QueryContainers.Layout(document, _style, retainStyles: false, pass =>
        {
            var cache = pass.Cache;
            _elementMap.Clear();
            _textMap.Clear();
            _counterUsers.Clear();
            _treeImages = _images.Version;
            var builder = new BoxTreeBuilder(_style, _images, nowMs, _elementMap, _textMap, _counterUsers);
            _root = builder.Build(document, cache);
            _countersInUse = builder.CountersRead;
            builtStyles = cache;
            RunLayout(measurer, viewport, abort, incremental: true);
            return new QueryContainers.PassLayout(_root, GeometryKept: false);
        });
        return builtStyles!;
    }

    private void RunLayout(
        ITextMeasurer measurer, Size viewport, CancellationToken abort, bool incremental,
        List<Box.Box>? scrollSink = null)
    {
        GeometryVersion++;
        var root = _root!;
        var block = new BlockLayout(measurer, viewport, _style.HasFirstLetterRules || _style.HasFirstLineRules, abort, incremental) { RelaidScrollerSink = scrollSink };
        block.Layout(root);
        var positioning = new PositionLayout(block, viewport, ScrollState, _style);
        positioning.LayoutPositioned(root);
    }

    /// <summary>
    /// Apply <paramref name="batch"/> to the retained tree, marking changed
    /// subtrees dirty. Returns false — asking the caller to fall back to a full
    /// rebuild — for any change the reconciler can't apply safely in place
    /// (structural change, display-level flip, unmapped target).
    /// </summary>
    private bool TryReconcile(IReadOnlyList<LayoutMutation> batch, double? nowMs)
    {
        // A mutation can resize a query container and restyle descendants
        // outside the dirty path; only the full build re-measures containers.
        if (_style.ContainerSizeLookup is not null)
        {
            return false;
        }

        ResetRecount();
        _svgChanges.Clear();
        _relaidNow.Clear();
        // A splice rebuilds the changed children of a parent and reuses the laid-out
        // boxes of the others. It walks all the parent's children, so a parent
        // splices once for all the insertions and removals under it, before the
        // other changes look up the boxes the splices built. A :has() or :empty
        // selector that a structural change can restyle elsewhere through, or an
        // unmapped parent, falls back to a full build.
        var spliceParents = new List<Element>();
        var seenParents = new HashSet<Element>(ReferenceEqualityComparer.Instance);
        foreach (var m in batch)
        {
            if (m.Kind is LayoutChangeKind.ChildInserted or LayoutChangeKind.ChildRemoved
                && !(m.Target is Element svgParent && OutermostSvg(svgParent) is not null))
            {
                if (_style.StructuralChangeNeedsFullRebuild || m.Target is not Element parent)
                {
                    return false;
                }

                if (seenParents.Add(parent))
                {
                    spliceParents.Add(parent);
                }
            }
        }

        foreach (var parent in spliceParents)
        {
            if (!SpliceChildren(parent, nowMs, new CascadeCache()))
            {
                return false;
            }
        }

        foreach (var m in batch)
        {
            switch (m.Kind)
            {
                case LayoutChangeKind.TextChanged when m.Target is Starling.Dom.Text { ParentElement: { } holder }
                    && OutermostSvg(holder) is { } outer:
                    SvgChanged(outer, holder, childList: true);
                    break;

                case LayoutChangeKind.LayoutRelevantAttr when m.Target is Element svgTarget && SvgContentOf(svgTarget) is { } outer:
                    SvgChanged(outer, svgTarget, childList: false);
                    break;

                case LayoutChangeKind.ChildInserted or LayoutChangeKind.ChildRemoved
                    when m.Target is Element svgParent && OutermostSvg(svgParent) is { } outer:
                    SvgChanged(outer, svgParent, childList: true);
                    break;

                case LayoutChangeKind.TextChanged when m.Target is Starling.Dom.Text { IsConnected: false }:
                    break;

                case LayoutChangeKind.TextChanged:
                    if (m.Target is not Starling.Dom.Text text
                        || !_textMap.TryGetValue(text, out var textBox))
                    {
                        return false;
                    }

                    textBox.Text = text.Data;
                    textBox.Fragments.Clear(); // force the inline pass to re-shape
                    MarkDirtyPath(textBox);
                    break;

                case LayoutChangeKind.LayoutRelevantAttr:
                    if (m.Target is not Element attrEl || !RebuildAndSplice(attrEl, nowMs, new CascadeCache()))
                    {
                        return false;
                    }

                    break;

                case LayoutChangeKind.ChildInserted:
                case LayoutChangeKind.ChildRemoved:
                    break;

                case LayoutChangeKind.StyleSheetsChanged or LayoutChangeKind.TopLayerChanged:
                    return false;
            }
        }

        if (!MarkAnimations(nowMs) || !UpdateReconciledSvgs(nowMs))
        {
            return false;
        }

        return RecountIfNeeded(nowMs);
    }

    private bool MarkAnimations(double? nowMs)
    {
        // An animation or transition changes its target's computed style off the
        // clock, with no DOM mutation to record — so mark every active target
        // dirty and re-cascade it at the current frame time. (Both engines key on
        // Element; ones that produce no box, e.g. display:none, are skipped.)
        //
        // BUT only when the animated property can actually move geometry. A
        // transform / opacity / color / shadow animation is paint- or
        // composite-time: the painter samples it off the clock at paint time, so
        // the box tree is unchanged and a relayout would be pure waste. Skipping
        // it matters a lot on real pages: an animated element usually sits inside
        // a flex / grid container, and marking it dirty forces that whole
        // formatting context to re-lay (and re-measure all its text) every frame
        // — the animations demo, whose cards are flex items, was doing ~46 text
        // measures and ~9 ms of layout per frame for transform-only spins.
        if (nowMs is not null)
        {
            var animated = _animatedNow;
            animated.Clear();
            foreach (var el in _style.AnimationEngine.ActiveElements)
            {
                animated.Add(el);
                if (!RelayoutAnimated(el, _style.AnimationEngine.HasLayoutAffectingProperty(el), nowMs))
                {
                    return false;
                }
            }

            foreach (var el in _style.TransitionEngine.ActiveElements)
            {
                animated.Add(el);
                if (!RelayoutAnimated(el, _style.TransitionEngine.HasLayoutAffectingProperty(el), nowMs))
                {
                    return false;
                }
            }

            // Restyling an element recomputes its frame, so the targets are copied first.
            foreach (var el in _style.Compositor.CustomPropertyLayoutTargets().ToArray())
            {
                animated.Add(el);
                if (!RelayoutAnimated(el, affectsLayout: true, nowMs))
                {
                    return false;
                }
            }

            // A box built while its element animated holds that frame's style,
            // so an element that stopped animating is built again from its own.
            foreach (var el in _frameAnimated)
            {
                if (!animated.Contains(el) && !RelayoutAnimated(el, affectsLayout: true, nowMs))
                {
                    return false;
                }
            }

            (_frameAnimated, _animatedNow) = (animated, _frameAnimated);
        }

        return true;
    }

    private bool ResetRecount()
    {
        _needsRecount = false;
        return true;
    }

    /// <summary>
    /// A rebuilt subtree is built without the counters of the elements before
    /// it, and an inserted or removed element moves the counters after it.
    /// Recomputes the counters over the retained tree and lays out again only
    /// the generated text whose value changed. Returns false when the change
    /// needs a full rebuild.
    /// </summary>
    private bool RecountIfNeeded(double? nowMs)
    {
        if (!_needsRecount || !_countersInUse || _root is null)
        {
            return true;
        }

        var changed = new List<Box.Box>();
        var builder = new BoxTreeBuilder(_style, _images, nowMs, _elementMap, _textMap);
        if (!builder.RecountCounters(_root, changed))
        {
            return false;
        }

        foreach (var box in changed)
        {
            MarkDirtyPath(box);
        }

        return true;
    }

    /// <summary>
    /// Records what a rebuild under <paramref name="element"/> did to the
    /// counters. A subtree that used no counter before the rebuild and uses
    /// none after it leaves every counter value as it was.
    /// </summary>
    private void NoteCounterUse(Element element, bool usedBefore, BoxTreeBuilder builder)
    {
        if (builder.CountersUsed)
        {
            // A build of an ancestor in the flat tree builds this subtree inside its own.
            for (var user = element; user is not null; user = FlatTree.InheritanceParent(user))
            {
                _counterUsers.Add(user);
            }
        }

        _needsRecount |= usedBefore || builder.CountersUsed;
    }

    private BoxTreeBuilder IncrementalBuilder(double? nowMs)
        => new(_style, _images, nowMs, _elementMap, _textMap, _counterUsers)
        {
            ScrollCandidates = ScrollState is null ? null : _builtScrollers,
        };

    private bool SpliceChildren(Element parent, double? nowMs, CascadeCache styles)
    {
        // A child of the root can be the body whose overflow the viewport takes.
        if (parent.ParentNode is Document || !_elementMap.TryGetValue(parent, out var parentBox))
        {
            return false;
        }

        var usedCounters = _counterUsers.Contains(parent);
        var builder = IncrementalBuilder(nowMs);
        if (!builder.SpliceChildren(parent, parentBox, styles))
        {
            return false;
        }

        _countersInUse |= builder.CountersRead;
        NoteCounterUse(parent, usedCounters, builder);

        MarkDirtyPath(parentBox);
        return true;
    }

    // The elements whose boxes a build at nowMs composed with their animations.
    private void RecordAnimated(double? nowMs)
    {
        _frameAnimated.Clear();
        if (nowMs is not null)
        {
            _frameAnimated.UnionWith(_style.AnimationEngine.ActiveElements);
            _frameAnimated.UnionWith(_style.TransitionEngine.ActiveElements);
            _frameAnimated.UnionWith(_style.Compositor.CustomPropertyLayoutTargets());
        }
    }

    // Builds again, once per frame, the box an animated element's frame
    // changes; false when that forces a full rebuild. An element inside an
    // svg, and the svg's own paint, update its drawing in place.
    private bool RelayoutAnimated(Element element, bool affectsLayout, double? nowMs)
    {
        if (OutermostSvg(element) is { } outer)
        {
            SvgChanged(outer, element, childList: false);
            if (!ReferenceEquals(outer, element))
            {
                return true;
            }
        }

        return !(affectsLayout || ChangesFixedContainment(element)) || !_relaidNow.Add(element) || MarkAnimated(element, nowMs);
    }

    // A paint-time animation, such as one of transform, can start or stop
    // making its element contain fixed descendants (css-transforms-1 §2,
    // web-animations-1 §5.7), which moves them.
    private bool ChangesFixedContainment(Element element)
        => _elementMap.TryGetValue(element, out var box) && box.Element == element && box.Style is { } built
            && PositionLayout.ContainsFixedDescendants(box, built)
                != PositionLayout.ContainsFixedDescendants(box, _style.Compositor.Sample(element, built));

    // The frame style RestyleInPlace gave a box and the static style it composed that from.
    private sealed class InPlaceStyle
    {
        public required ComputedStyle Frame { get; set; }

        public required ComputedStyle Static { get; init; }
    }

    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<Box.Box, InPlaceStyle> _restyledInPlace = new();

    private bool MarkAnimated(Element el, double? nowMs)
    {
        if (!_elementMap.TryGetValue(el, out var box))
        {
            return true; // no box (display:none) — nothing to do
        }

        var styles = new CascadeCache();
        return (nowMs is { } t && RestyleInPlace(el, box, t, styles)) || RebuildAndSplice(el, nowMs, styles);
    }

    /// <summary>
    /// Gives <paramref name="box"/>, the block box of an animated element, its
    /// style at <paramref name="nowMs"/> and marks it for layout, when the new
    /// style keeps the box's structure: it differs only in properties whose
    /// change needs layout or paint, and no other box takes a value from the
    /// differing ones. False, changing nothing, when the boxes must be built again.
    /// </summary>
    private bool RestyleInPlace(Element element, Box.Box box, double nowMs, CascadeCache styles)
    {
        if (box is not BlockBox || box.Element != element || box.IsInlineSplitPiece || box.Style is not { } old
            || box.Parent is not { } slot || !IsAttached(slot) || box.Kind == BoxKind.AnonymousBlock
            || TableBoxes.IsTable(TableBoxes.Display(box)) || TableBoxes.IsTableInternal(TableBoxes.Display(box))
            || FlatTree.InheritanceParent(element) is not { } parent
            || !_elementMap.TryGetValue(parent, out var parentBox) || parentBox.Element != parent
            || parentBox.Style is not { } parentStyle
            || element.OwnerDocument?.DocumentElement is not { } root
            || !_elementMap.TryGetValue(root, out var rootBox) || rootBox.Style is not { } rootStyle)
        {
            return false;
        }

        // A box this restyled last frame, whose style no change replaced since, keeps the static
        // style it had then, so a frame skips the cascade.
        var kept = _restyledInPlace.TryGetValue(box, out var entry) && ReferenceEquals(entry.Frame, old) ? entry : null;
        var staticStyle = kept?.Static ?? _style.Compute(element, context: null, styles);

        // The parent's and the root's boxes hold their styles for this frame:
        // an element whose animation changes what it passes on builds its subtree again.
        var frame = _style.Compositor.Compose(element, staticStyle, nowMs, parentStyle, StyleEngine.RootFontOf(rootStyle));
        if (_root is { OverflowPropagation: var propagation })
        {
            if (ReferenceEquals(propagation.Source, element)
                && Scroll.ViewportOverflowPropagation.OverflowOf(frame) != propagation.Overflow)
            {
                return false;
            }

            frame = propagation.UsedStyle(element, frame);
        }

        if (!ReferenceEquals(frame.CustomProperties, old.CustomProperties)
            && !SameCustomProperties(frame.CustomProperties, old.CustomProperties))
        {
            return false;
        }

        var inheritedChanges = false;
        var all = PropertyRegistry.All;
        for (var i = 0; i < all.Count; i++)
        {
            var property = all[i];
            var before = old.Get(property);
            var now = frame.Get(property);
            if (Equals(before, now))
            {
                continue;
            }

            if (PropertyRegistry.ChangeOf(property) is not (PropertyChange.Layout or PropertyChange.Paint))
            {
                return false;
            }

            inheritedChanges |= PropertyRegistry.Inherits(property);

            // A child box that holds the old value may hold it by inherit, which a build would change.
            foreach (var child in box.Children)
            {
                if (child is not TextBox && child.Style is { } childStyle && Equals(childStyle.Get(property), before))
                {
                    return false;
                }
            }
        }

        // An inherited value reaches the text the element holds, whose boxes share its style,
        // and no further.
        foreach (var child in box.Children)
        {
            if (inheritedChanges && !(child is TextBox && ReferenceEquals(child.Style, old)))
            {
                return false;
            }
        }

        // Fixed descendants keep the placement their containing block gave them,
        // so a box that starts or stops containing them is built again.
        if (PositionLayout.ContainsFixedDescendants(box, frame) != PositionLayout.ContainsFixedDescendants(box, old))
        {
            return false;
        }

        box.Style = frame;
        foreach (var child in box.Children)
        {
            if (child is TextBox && ReferenceEquals(child.Style, old))
            {
                child.Style = frame;
            }
        }

        if (kept is null)
        {
            _restyledInPlace.AddOrUpdate(box, new InPlaceStyle { Frame = frame, Static = staticStyle });
        }
        else
        {
            kept.Frame = frame;
        }

        MarkDirtyPath(box);
        return true;

        static bool SameCustomProperties(
            IReadOnlyDictionary<string, IReadOnlyList<Starling.Css.Parser.CssComponentValue>> a,
            IReadOnlyDictionary<string, IReadOnlyList<Starling.Css.Parser.CssComponentValue>> b)
        {
            if (a.Count != b.Count)
            {
                return false;
            }

            foreach (var (name, value) in a)
            {
                if (!b.TryGetValue(name, out var other) || !value.SequenceEqual(other))
                {
                    return false;
                }
            }

            return true;
        }
    }

    /// <summary>
    /// Rebuild <paramref name="element"/>'s box subtree (re-cascading it at
    /// <paramref name="nowMs"/>) and splice it into the retained tree in place of
    /// its old box, then mark the path dirty. A box that changed level joins
    /// its parent's children, which are bucketed again. Returns false (forcing
    /// a full rebuild) if the element isn't mapped, is the root, no longer
    /// produces a single box, or changed level where the parent's children
    /// cannot be bucketed again.
    /// </summary>
    private bool RebuildAndSplice(Element element, double? nowMs, CascadeCache styles)
    {
        if (!_elementMap.TryGetValue(element, out var oldBox))
        {
            return false;
        }

        var slot = oldBox.Parent;
        if (slot is null)
        {
            return false; // the root element — full rebuild is simpler
        }

        var usedCounters = _counterUsers.Contains(element);
        var builder = IncrementalBuilder(nowMs);
        var splice = oldBox.InTopLayer
            ? BuildTopLayerElement(element, oldBox, builder, styles)
            : BuildInFlowElement(element, oldBox, slot, builder, styles);
        if (splice is null || !KeepsOverflowPropagation(builder, element, styles))
        {
            return false;
        }

        _countersInUse |= builder.CountersRead;
        NoteCounterUse(element, usedCounters, builder);
        return splice();
    }

    // Builds an in-flow element's boxes again; the result puts them in place of its old box.
    private Func<bool>? BuildInFlowElement(Element element, Box.Box oldBox, Box.Box slot, BoxTreeBuilder builder, CascadeCache styles)
    {
        // Entries can name boxes of replaced or refused subtrees.
        var index = slot.Children.IndexOf(oldBox);
        if (index < 0 || !IsAttached(slot))
        {
            return null;
        }

        var newBox = builder.RebuildElementSubtree(element, slot.Style, BoxTreeBuilder.EstablishesFlexOrGridItems(slot.Style), styles);
        if (newBox is null)
        {
            return null;
        }

        return () =>
        {
            if (newBox.Kind != oldBox.Kind || BlockLayout.IsFloat(newBox.Style) != BlockLayout.IsFloat(oldBox.Style))
            {
                // A level change buckets the parent's children again, and so does
                // a float change: a float joins the inline content around it.
                var parentBox = slot.Kind == BoxKind.AnonymousBlock ? slot.Parent : slot;
                if (parentBox is null || !builder.SpliceLevelChange(parentBox, oldBox, newBox, styles))
                {
                    return false;
                }

                MarkDirtyPath(newBox);
                return true;
            }

            newBox.Parent = slot;
            slot.Children[index] = newBox;
            oldBox.Parent = null; // detach, so IsAttached sees replaced subtrees as dead
            MarkDirtyPath(newBox);
            return true;
        };
    }

    // Builds a top-layer element's boxes again; the result puts them in place of its old box
    // and the ::backdrop box before it.
    private Func<bool>? BuildTopLayerElement(Element element, Box.Box oldBox, BoxTreeBuilder builder, CascadeCache styles)
    {
        if (_root is not { } root || !ReferenceEquals(oldBox.Parent, root) || !ReferenceEquals(oldBox.Element, element)
            || root.Children.IndexOf(oldBox) is not (>= 0 and var index))
        {
            return null;
        }

        var start = index > 0 && ReferenceEquals(root.Children[index - 1].BackdropOf, element) ? index - 1 : index;
        var parentFrame = FlatTree.InheritanceParent(element) is { } parent && _elementMap.TryGetValue(parent, out var parentBox)
            ? parentBox.Style
            : null;
        var boxes = builder.RebuildTopLayerElement(element, root, parentFrame, styles);
        if (boxes.Count(b => b.BackdropOf is null) != 1)
        {
            return null;
        }

        return () =>
        {
            for (var i = start; i <= index; i++)
            {
                root.Children[i].Parent = null;
            }

            root.Children.RemoveRange(start, index - start + 1);
            root.Children.InsertRange(start, boxes);
            foreach (var box in boxes)
            {
                box.Parent = root;
                MarkDirtyPath(box);
            }

            return true;
        };
    }

    /// <summary>Mark <paramref name="box"/> and every ancestor up to the root as
    /// subtree-dirty, so the block pass recomputes the whole root-to-change path
    /// while reusing the clean subtrees that hang off it.</summary>
    private static void MarkDirtyPath(Box.Box box)
    {
        for (Box.Box? b = box; b is not null; b = b.Parent)
        {
            b.SubtreeDirty = true;
        }
    }
}

internal static partial class LayoutSessionLog
{
    [LoggerMessage(Level = LogLevel.Error, Message = "incremental layout diverged from full rebuild: {Divergence}")]
    public static partial void IncrementalDivergence(ILogger logger, string divergence);
}
