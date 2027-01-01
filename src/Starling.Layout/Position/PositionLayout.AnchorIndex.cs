// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Css.Cascade;
using Starling.Css.Properties;
using Starling.Css.Values;
using Starling.Dom;
using Starling.Layout.Box;
using Starling.Layout.Compositor;
using Starling.Layout.Inline;

namespace Starling.Layout.Position;

internal sealed partial class PositionLayout
{
    private AnchorIndex? _anchors;

    // A display:contents wrapper participates in name scoping even though it
    // cannot generate an anchor. Nested wrappers are recorded inside out.
    private static readonly ConditionalWeakTable<Box.Box, List<(Element Origin, ComputedStyle Style)>> ContentsScopes = new();

    internal static void RecordContentsScope(Box.Box parent, int first, Element origin, ComputedStyle style)
    {
        for (var i = first; i < parent.Children.Count; i++)
        {
            ContentsScopes.GetOrCreateValue(parent.Children[i]).Add((origin, style));
        }
    }

    private AnchorIndex Anchors(Box.Box box)
    {
        if (_anchors is null)
        {
            while (box.Parent is { } parent)
            {
                box = parent;
            }
            _anchors = new AnchorIndex(box);
        }
        return _anchors;
    }

    // CSS Anchor Positioning 1 §2. Keep candidates in flat-tree order,
    // including later in-flow siblings whose layout has already finished.
    // The index lasts for one positioning pass and stores no coordinates.
    private sealed class AnchorIndex
    {
        private readonly record struct Name(ShadowRoot? Tree, string Ident);
        private readonly record struct Entry(Box.Box? ContainingBlock, int Order, int Layer, bool OutOfFlow);

        private readonly Dictionary<Name, List<Box.Box>> _names = [];
        private readonly Dictionary<Element, Box.Box> _elements = [];
        private readonly Dictionary<Box.Box, Entry> _entries = [];
        private List<(Box.Box Anchor, Box.Box Target, Rect Bounds, bool Scrolled)>? _late;

        internal Box.Box Root { get; }

        public AnchorIndex(Box.Box root)
        {
            Root = root;
            var pending = new Stack<(Box.Box Box, Box.Box? Absolute, Box.Box? Fixed, int Layer)>();
            pending.Push((root, null, null, 0));
            var lastLayer = 0;
            while (pending.TryPop(out var frame))
            {
                var (box, absolute, fixedBox, layer) = frame;
                if (box.InTopLayer)
                {
                    absolute = fixedBox = null;
                    layer = ++lastLayer;
                }

                var kind = PositionParser.ParseKind(box.Style);
                var containing = kind switch
                {
                    PositionKind.Absolute => absolute,
                    PositionKind.Fixed => fixedBox,
                    _ => EnclosingBox(box),
                };
                _entries.Add(box, new Entry(containing, _entries.Count, layer, kind is PositionKind.Absolute or PositionKind.Fixed));
                if (box.Element is { } element && box.GeneratedFor is null)
                {
                    _elements.TryAdd(element, box);
                }
                if ((box.Element is not null || box.GeneratedFor is not null) && box.Style is { } style)
                {
                    var names = style.Get(PropertyId.AnchorName);
                    if (names is CssValueList list)
                    {
                        foreach (var member in list.Values)
                        {
                            Register(box, style, member);
                        }
                    }
                    else
                    {
                        Register(box, style, names);
                    }
                }

                if (box.Children.Count == 0)
                {
                    continue;
                }
                if (ContainsFixedDescendants(box, box.Style))
                {
                    fixedBox = absolute = CanonicalBox(box);
                }
                else if (kind != PositionKind.Static)
                {
                    absolute = CanonicalBox(box);
                }
                for (var i = box.Children.Count - 1; i >= 0; i--)
                {
                    pending.Push((box.Children[i], absolute, fixedBox, layer));
                }
            }
        }

        private Box.Box? EnclosingBox(Box.Box box)
        {
            // The box tree hoists a block child out of its split inline.
            // The inline containing block still encloses it in the DOM.
            if (box.IsBlockInInline && EnclosingInlinePiece(box) is { } inline)
            {
                return CanonicalBox(inline);
            }
            return box.Parent is { } parent ? CanonicalBox(parent) : null;
        }

        private Box.Box CanonicalBox(Box.Box box)
        {
            if (box is InlineBox { Element: { } element }
                && _elements.TryGetValue(element, out var first)
                && first is InlineBox
                && !ReferenceEquals(first, box))
            {
                return first;
            }
            return box;
        }

        private static InlineBox? EnclosingInlinePiece(Box.Box box)
        {
            if (box.Parent is not { } parent || box.Element?.ParentElement is not { } parentElement)
            {
                return null;
            }
            for (var element = parentElement; element is not null; element = element.ParentElement)
            {
                if (FindInlinePiece(parent, element) is { } piece
                    && (PositionParser.ParseKind(piece.Style) != PositionKind.Static
                        || ContainsFixedDescendants(piece, piece.Style)))
                {
                    return piece;
                }
            }
            return null;
        }

        private static InlineBox? FindInlinePiece(Box.Box node, Element element)
        {
            foreach (var child in node.Children)
            {
                if (child is InlineBox inline && ReferenceEquals(inline.Element, element))
                {
                    return inline;
                }
                if (child is InlineBox or AnonymousBlockBox && FindInlinePiece(child, element) is { } nested)
                {
                    return nested;
                }
            }
            return null;
        }

        private void Register(Box.Box box, ComputedStyle style, CssValue value)
        {
            if (value is not CssKeyword keyword || !keyword.Ident.StartsWith("--", StringComparison.Ordinal))
            {
                return;
            }
            var name = new Name(style.AnchorTree(PropertyId.AnchorName), keyword.Ident);
            if (!_names.TryGetValue(name, out var candidates))
            {
                _names.Add(name, candidates = []);
            }
            candidates.Add(box);
        }

        public Box.Box? Default(Box.Box target)
        {
            var source = target;
            while (source.Style?.Get(PropertyId.PositionAnchor) is CssKeyword { Name: "match-parent" }
                && source.Parent is { } parent)
            {
                source = parent;
            }
            if (source.Style is not { } style || style.Get(PropertyId.PositionAnchor) is not CssKeyword keyword)
            {
                return null;
            }
            Box.Box? anchor;
            if (keyword.Name is "auto" or "normal")
            {
                if (keyword.Name == "normal" && style.Get(PropertyId.PositionArea) is CssKeyword { Name: "none" })
                {
                    return null;
                }
                anchor = source.Element is { } element && HtmlPopover.ImplicitAnchor(element) is { } invoker
                    && _elements.TryGetValue(invoker, out var implicitBox) && Eligible(implicitBox, source) ? implicitBox : null;
            }
            else
            {
                anchor = Find(source, keyword.Ident, style.AnchorTree(PropertyId.PositionAnchor));
            }
            return anchor is not null && (source == target || Eligible(anchor, target)) ? anchor : null;
        }

        public Box.Box? Find(Box.Box target, string ident, ShadowRoot? tree)
        {
            // Local CSS names match in this tree and ancestor trees. The
            // closest eligible ancestor wins, then the last in flat order.
            for (var ancestor = target.Parent; ancestor is not null; ancestor = ancestor.Parent)
            {
                if ((ancestor.Element is null && ancestor.GeneratedFor is null) || ancestor.Style is not { } style
                    || !Names(style.Get(PropertyId.AnchorName), ident))
                {
                    continue;
                }
                var name = new Name(style.AnchorTree(PropertyId.AnchorName), ident);
                if (VisibleFrom(name.Tree, tree) && Eligible(ancestor, target)
                    && ReferenceEquals(Scope(ancestor, name), Scope(target, name)))
                {
                    return ancestor;
                }
            }

            var latest = -1;
            Box.Box? found = null;
            while (true)
            {
                var name = new Name(tree, ident);
                if (_names.TryGetValue(name, out var candidates))
                {
                    var scope = Scope(target, name);
                    for (var i = candidates.Count - 1; i >= 0; i--)
                    {
                        var box = candidates[i];
                        var order = _entries[box].Order;
                        if (order <= latest)
                        {
                            break;
                        }
                        if (Eligible(box, target) && ReferenceEquals(Scope(box, name), scope))
                        {
                            found = box;
                            latest = order;
                            break;
                        }
                    }
                }
                if (tree is null)
                {
                    return found;
                }
                tree = tree.Host.GetRootNode(default) as ShadowRoot;
            }

            static bool VisibleFrom(ShadowRoot? source, ShadowRoot? target)
            {
                while (source != target && target is not null)
                {
                    target = target.Host.GetRootNode(default) as ShadowRoot;
                }
                return source == target;
            }

            static bool Names(CssValue names, string ident)
            {
                if (names is CssValueList list)
                {
                    foreach (var value in list.Values)
                    {
                        if (value is CssKeyword member && member.Ident == ident)
                        {
                            return true;
                        }
                    }
                }
                return names is CssKeyword single && single.Ident == ident;
            }
        }

        // A later in-flow sibling can establish its own containing block.
        // Its positioned descendants are eligible even before this walk has
        // given them frames. Revisit only if the measured rectangle changed.
        public Rect Measure(Box.Box anchor, Box.Box target, Scroll.ScrollStateStore? scroll)
        {
            var bounds = Bounds(anchor, target.ContainingBlockBox, scroll, target.FixedToViewport);
            var order = _entries[target].Order;
            for (var ancestor = anchor; ancestor is not null && _entries[ancestor].Order > order;
                ancestor = _entries[ancestor].ContainingBlock)
            {
                if (_entries[ancestor].OutOfFlow)
                {
                    (_late ??= []).Add((anchor, target, bounds, scroll is not null));
                    break;
                }
            }
            return bounds;
        }

        public bool LateGeometryChanged(Scroll.ScrollStateStore? scroll)
        {
            if (_late is not null)
            {
                foreach (var (anchor, target, bounds, scrolled) in _late)
                {
                    if (Bounds(anchor, target.ContainingBlockBox, scrolled ? scroll : null, target.FixedToViewport) != bounds)
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        private static object? Scope(Box.Box child, Name name)
        {
            for (var current = child; current is not null; current = current.Parent)
            {
                if (current.Style is { } style && Scopes(style, name))
                {
                    return current;
                }
                if (ContentsScopes.TryGetValue(current, out var wrappers))
                {
                    foreach (var (origin, wrapper) in wrappers)
                    {
                        if (Scopes(wrapper, name))
                        {
                            return origin;
                        }
                    }
                }
            }
            return null;
        }

        private static bool Scopes(ComputedStyle style, Name name)
        {
            if (style.AnchorTree(PropertyId.AnchorScope) != name.Tree)
            {
                return false;
            }
            var scope = style.Get(PropertyId.AnchorScope);
            if (scope is CssKeyword single)
            {
                return single.Name == "all" || single.Ident == name.Ident;
            }
            if (scope is CssValueList list)
            {
                foreach (var value in list.Values)
                {
                    if (value is CssKeyword member && member.Ident == name.Ident)
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        private bool Eligible(Box.Box candidate, Box.Box target)
        {
            var query = _entries[target];
            for (Box.Box? current = candidate; current is not null && current != target;)
            {
                var entry = _entries[current];
                if (entry.ContainingBlock == query.ContainingBlock)
                {
                    return entry.Layer < query.Layer || (entry.Layer == query.Layer
                        && (!entry.OutOfFlow || entry.Order < query.Order));
                }
                current = entry.ContainingBlock;
            }
            return false;
        }

        public static bool InViewport(Box.Box box)
        {
            for (var current = box; current is not null; current = current.ContainingBlockBox)
            {
                if (current.FixedToViewport)
                {
                    return true;
                }
            }
            return false;
        }

        public static Rect Bounds(Box.Box box, Box.Box? containingBlock, Scroll.ScrollStateStore? scroll = null, bool fixedToViewport = false)
        {
            if (box is InlineBox { Metrics: not null } inline)
            {
                List<InlineBox> pieces = [];
                if (inline.IsInlineSplitPiece)
                {
                    InlineBoxFragments.CollectPieces(inline, pieces);
                }
                else
                {
                    pieces.Add(inline);
                }

                Rect? result = null;
                List<Rect> rects = [];
                foreach (var piece in pieces)
                {
                    if (piece.Metrics is not { } metrics)
                    {
                        continue;
                    }
                    rects.Clear();
                    InlineBoxFragments.CollectBorderBoxes(piece, metrics, rects);
                    Rect? local = null;
                    foreach (var rect in rects)
                    {
                        // A wrap can leave an empty opening on the preceding line.
                        if (rect.Width > 0 && rect.Height > 0)
                        {
                            local = local is { } bounds ? Union(bounds, rect) : rect;
                        }
                    }
                    if (rects.Count != 0)
                    {
                        var mapped = Map(piece, local ?? rects[0]);
                        result = result is { } current ? Union(current, mapped) : mapped;
                    }
                }
                if (result is { } combined)
                {
                    return combined;
                }
            }
            return Map(box, new Rect(0, 0, box.Frame.Width, box.Frame.Height));

            Rect Map(Box.Box piece, Rect local)
            {
                var target = MapTarget(piece, containingBlock);
                var map = BoxCoordinates.MapWithin(piece, target, TransformInputs.LayoutStyles, scroll,
                    excludeSharedScroll: containingBlock is not null || !fixedToViewport, ignoreSticky: false);
                var mapped = map.MapBounds(local);
                if (containingBlock is null)
                {
                    return ViewportBounds(mapped, piece, scroll, fixedToViewport);
                }
                var (x, y) = BoxCoordinates.LayoutOrigin(target ?? containingBlock);
                return mapped with { X = mapped.X + x, Y = mapped.Y + y };
            }
        }

        private static Rect ViewportBounds(Rect result, Box.Box box, Scroll.ScrollStateStore? scroll, bool fixedToViewport)
        {
            // A fixed subtree is already in viewport coordinates. A document
            // target needs the inverse of the viewport's scroll translation.
            if (scroll is not null && !fixedToViewport && InViewport(box))
            {
                var root = scroll.Root;
                return result with { X = result.X + root.OffsetX, Y = result.Y + root.OffsetY };
            }
            return result;
        }

        private static Box.Box? MapTarget(Box.Box box, Box.Box? containingBlock)
        {
            if (containingBlock is null || IsAncestorOrSelf(containingBlock, box))
            {
                return containingBlock;
            }
            // A split inline containing block is not an ancestor box of its
            // block child; both live under the same formatting context.
            return LowestCommonAncestor(box, containingBlock);
        }

        private static bool IsAncestorOrSelf(Box.Box ancestor, Box.Box box)
        {
            for (var current = box; current is not null; current = current.Parent)
            {
                if (ReferenceEquals(current, ancestor))
                {
                    return true;
                }
            }
            return false;
        }

        private static Box.Box? LowestCommonAncestor(Box.Box first, Box.Box second)
        {
            var ancestors = new HashSet<Box.Box>(ReferenceEqualityComparer.Instance);
            for (var current = first; current is not null; current = current.Parent)
            {
                ancestors.Add(current);
            }
            for (var current = second; current is not null; current = current.Parent)
            {
                if (ancestors.Contains(current))
                {
                    return current;
                }
            }
            return null;
        }

        private static Rect Union(Rect first, Rect second)
        {
            var left = Math.Min(first.X, second.X);
            var top = Math.Min(first.Y, second.Y);
            var right = Math.Max(first.Right, second.Right);
            var bottom = Math.Max(first.Bottom, second.Bottom);
            return new Rect(left, top, right - left, bottom - top);
        }
    }
}
