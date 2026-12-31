// SPDX-License-Identifier: Apache-2.0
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
                    _ => box.Parent,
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
                    fixedBox = absolute = box;
                }
                else if (kind != PositionKind.Static)
                {
                    absolute = box;
                }
                for (var i = box.Children.Count - 1; i >= 0; i--)
                {
                    pending.Push((box.Children[i], absolute, fixedBox, layer));
                }
            }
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
            var name = new Name(tree, ident);
            if (!_names.TryGetValue(name, out var candidates))
            {
                return null;
            }
            var scope = Scope(target, name);
            for (var i = candidates.Count - 1; i >= 0; i--)
            {
                var box = candidates[i];
                if (Eligible(box, target) && Scope(box, name) == scope)
                {
                    return box;
                }
            }
            return null;
        }

        private static Box.Box? Scope(Box.Box child, Name name)
        {
            for (var current = child; current is not null; current = current.Parent)
            {
                if (current.Style is not { } style || style.AnchorTree(PropertyId.AnchorScope) != name.Tree)
                {
                    continue;
                }
                var scope = style.Get(PropertyId.AnchorScope);
                if (scope is CssKeyword single && (single.Name == "all" || single.Ident == name.Ident))
                {
                    return current;
                }
                if (scope is CssValueList list)
                {
                    foreach (var value in list.Values)
                    {
                        if (value is CssKeyword member && member.Ident == name.Ident)
                        {
                            return current;
                        }
                    }
                }
            }
            return null;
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

        public static Rect Bounds(Box.Box box, Box.Box? containingBlock, Scroll.ScrollStateStore? scroll = null, bool fixedToViewport = false)
        {
            var local = new Rect(0, 0, box.Frame.Width, box.Frame.Height);
            if (box is InlineBox { Metrics: { } metrics } inline)
            {
                List<InlineBoxFragment> fragments = [];
                InlineBoxFragments.Collect(inline, metrics, fragments);
                if (fragments.Count > 0)
                {
                    local = fragments[0].BorderBox;
                    for (var i = 1; i < fragments.Count; i++)
                    {
                        var other = fragments[i].BorderBox;
                        var left = Math.Min(local.X, other.X);
                        var top = Math.Min(local.Y, other.Y);
                        local = new Rect(left, top, Math.Max(local.Right, other.Right) - left, Math.Max(local.Bottom, other.Bottom) - top);
                    }
                }
            }
            var map = BoxCoordinates.MapWithin(box, containingBlock, TransformInputs.LayoutStyles, scroll,
                excludeSharedScroll: containingBlock is not null || !fixedToViewport);
            var result = map.MapBounds(local);
            if (containingBlock is null)
            {
                return result;
            }
            var (x, y) = BoxCoordinates.LayoutOrigin(containingBlock);
            return result with { X = result.X + x, Y = result.Y + y };
        }
    }
}
