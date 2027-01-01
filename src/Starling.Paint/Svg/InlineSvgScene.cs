// SPDX-License-Identifier: Apache-2.0
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;
using SixLabors.ImageSharp;
using Starling.Common.Image;
using Starling.Css.Cascade;
using Starling.Css.Properties;
using Starling.Css.Transforms;
using Starling.Css.Values;
using Starling.Dom;
using Starling.Dom.Svg;
using Starling.Layout.Tree;

namespace Starling.Paint.Svg;

/// <summary>
/// The inline <c>&lt;svg&gt;</c> elements of one document as a retained SVG
/// render tree. Each element keeps one
/// tree node, updated in place from its attributes and computed style, so a
/// change rewrites only the nodes it reaches and nothing is parsed again.
/// <c>url(#id)</c> and <c>href</c> resolve across every svg of the document.
/// </summary>
public sealed class InlineSvgScene
{
    private static readonly ConditionalWeakTable<Document, InlineSvgScene> s_documents = new();
    // Every property the render tree reads. Each node declares the computed
    // value as a style declaration, which wins over its attributes.
    private static readonly (PropertyId Id, string Name)[] s_paintProperties =
    [
        (PropertyId.Fill, "fill"),
        (PropertyId.FillOpacity, "fill-opacity"),
        (PropertyId.FillRule, "fill-rule"),
        (PropertyId.Stroke, "stroke"),
        (PropertyId.StrokeWidth, "stroke-width"),
        (PropertyId.StrokeOpacity, "stroke-opacity"),
        (PropertyId.StrokeDasharray, "stroke-dasharray"),
        (PropertyId.StrokeDashoffset, "stroke-dashoffset"),
        (PropertyId.StrokeLinecap, "stroke-linecap"),
        (PropertyId.StrokeLinejoin, "stroke-linejoin"),
        (PropertyId.StrokeMiterlimit, "stroke-miterlimit"),
        (PropertyId.PaintOrder, "paint-order"),
        (PropertyId.VectorEffect, "vector-effect"),
        (PropertyId.MarkerStart, "marker-start"),
        (PropertyId.MarkerMid, "marker-mid"),
        (PropertyId.MarkerEnd, "marker-end"),
        (PropertyId.ClipRule, "clip-rule"),
        (PropertyId.ClipPath, "clip-path"),
        (PropertyId.MaskImage, "mask"),
        (PropertyId.Filter, "filter"),
        (PropertyId.Perspective, "perspective"),
        (PropertyId.PerspectiveOrigin, "perspective-origin"),
        (PropertyId.StopColor, "stop-color"),
        (PropertyId.StopOpacity, "stop-opacity"),
        (PropertyId.FloodColor, "flood-color"),
        (PropertyId.FloodOpacity, "flood-opacity"),
        (PropertyId.Opacity, "opacity"),
        (PropertyId.MixBlendMode, "mix-blend-mode"),
        (PropertyId.Visibility, "visibility"),
        (PropertyId.Display, "display"),
        (PropertyId.FontFamily, "font-family"),
        (PropertyId.FontSize, "font-size"),
    ];

    private readonly Document _document;
    private readonly ConditionalWeakTable<Element, Entry> _nodes = [];
    private readonly ConditionalWeakTable<Text, SvgNode.TextChunk> _texts = [];
    private readonly ConditionalWeakTable<Element, SvgImage> _images = [];

    // The images whose references reached into each svg's tree, by that tree's root.
    private readonly ConditionalWeakTable<SvgNode, HashSet<SvgImage>> _dependents = [];

    // The svgs a reference reached that no layout syncs, such as a zero-size
    // or display: none svg of shared defs. Each sync brings them up to date.
    private readonly HashSet<Element> _unlaidRoots = [];

    // Styles resource lookups of svgs not yet in the tree; the last sync's.
    private Func<Element, ComputedStyle>? _styleOf;

    // Advances on every change, so an image that reached into another svg
    // knows to draw again.
    private int _version;

    private Change? _change;

    // Every id an href of a synced element has named; content under one draws where the reference does too.
    private readonly HashSet<string> _hrefTargets = new(StringComparer.Ordinal);

    private InlineSvgScene(Document document)
    {
        _document = document;
    }

    /// <summary>The scene of <paramref name="document"/>.</summary>
    public static InlineSvgScene For(Document document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return s_documents.GetValue(document, static d => new InlineSvgScene(d));
    }

    /// <summary>
    /// Brings the tree of <paramref name="svg"/> up to date with the DOM and
    /// <paramref name="styleOf"/>, and returns its image. The image is the
    /// same object across calls; it draws again after a change.
    /// <paramref name="budget"/> charges the image's rasters when the image
    /// is first made.
    /// </summary>
    public SvgImage Sync(Element svg, Func<Element, ComputedStyle> styleOf, PixelBudget? budget)
    {
        ArgumentNullException.ThrowIfNull(svg);
        ArgumentNullException.ThrowIfNull(styleOf);
        _styleOf = styleOf;
        _unlaidRoots.Remove(svg);
        foreach (var root in _unlaidRoots)
        {
            if (root.IsConnected && !_images.TryGetValue(root, out _) && SyncElement(root, styleOf, parentStyle: null, parent: null, out var unlaid))
            {
                _version++;
                RefreshDependents(unlaid!.Node);
            }
        }

        _images.TryGetValue(svg, out var existing);
        var change = _change = new Change(existing, _hrefTargets);
        bool changed;
        Entry? entry;
        try
        {
            changed = SyncElement(svg, styleOf, parentStyle: null, parent: null, out entry);
        }
        finally
        {
            _change = null;
        }

        if (changed)
        {
            _version++;
            RefreshDependents(entry!.Node);
        }

        var color = entry!.Style.GetColor(PropertyId.Color);
        if (!_images.TryGetValue(svg, out var image) || !ReferenceEquals(image.Root, entry.Node))
        {
            var root = (SvgNode.OuterSvg)entry.Node;
            var references = new References(this, root);
            image = SvgImage.FromTree(root, references, color, budget, _version);
            references.Owner = image;
            _images.AddOrUpdate(svg, image);
        }
        else if (changed)
        {
            // A resource in another svg may have changed too, and a region redraw would miss it.
            image.Refresh(color, _version, image.ReachesOtherSvgs ? null : change.Region());
        }
        else if ((image.ReachesOtherSvgs && image.SceneVersion != _version) || !Equals(image.CurrentColor, color))
        {
            image.Refresh(color, _version, changed: null);
        }

        return image;
    }

    // An image that drew from a changed tree draws again, whichever order the svgs sync in.
    private void RefreshDependents(SvgNode root, List<(Element Svg, Layout.Rect? Region)>? damage = null)
    {
        if (_dependents.TryGetValue(root, out var images))
        {
            foreach (var image in images)
            {
                image.Refresh(image.CurrentColor, _version, changed: null);
                if (image.Root.Element is { } svg)
                {
                    damage?.Add((svg, null));
                }
            }
        }
    }

    /// <summary>
    /// Brings the tree of <paramref name="svg"/> up to date with the elements
    /// in <paramref name="changed"/>, whose attributes or styles changed, and
    /// in <paramref name="childLists"/>, whose children or text changed. Only
    /// those nodes, and children whose inherited paint they changed, are read
    /// again. Returns the svgs to repaint, this one within the region of its
    /// <paramref name="contentSize"/> content box the change reaches, or a
    /// rebuild when its natural size changed or it has no tree yet.
    /// </summary>
    public InlineSvgUpdate Update(Element svg, IReadOnlyCollection<Element> changed, IReadOnlyCollection<Element> childLists,
        Func<Element, ComputedStyle> styleOf, Layout.Size? contentSize)
    {
        ArgumentNullException.ThrowIfNull(svg);
        ArgumentNullException.ThrowIfNull(styleOf);
        var laid = _images.TryGetValue(svg, out var image);
        if (!_nodes.TryGetValue(svg, out var rootEntry))
        {
            // A reference to an svg no layout reached syncs it when it first draws.
            return laid ? InlineSvgUpdate.Rebuild.Instance : InlineSvgUpdate.Repaint.None;
        }

        _styleOf = styleOf;
        var change = _change = new Change(image, _hrefTargets);
        var touched = false;
        try
        {
            foreach (var parent in childLists)
            {
                touched |= SyncChildList(svg, parent, styleOf);
            }

            var pending = new Queue<Element>(changed);
            var seen = new HashSet<Element>(changed);
            while (pending.TryDequeue(out var element))
            {
                touched |= SyncOne(svg, element, styleOf, pending, seen);
            }
        }
        finally
        {
            _change = null;
        }

        var color = rootEntry.Style.GetColor(PropertyId.Color);
        if (!touched && (!laid || Equals(image!.CurrentColor, color)))
        {
            return InlineSvgUpdate.Repaint.None;
        }

        _version++;
        var damage = new List<(Element Svg, Layout.Rect? Region)>();
        RefreshDependents(rootEntry.Node, damage);
        if (laid)
        {
            var natural = image!.Natural;
            var region = image.ReachesOtherSvgs || !Equals(image.CurrentColor, color) ? null : change.Region();
            image.Refresh(color, _version, region);
            if (image.Natural != natural)
            {
                return InlineSvgUpdate.Rebuild.Instance;
            }

            damage.Add((svg, region is { } r && contentSize is { Width: > 0, Height: > 0 } size ? ContentRegion(image, r, size) : null));
        }

        return new InlineSvgUpdate.Repaint(damage);
    }

    // A region of the root's user space as a rect of the content box, in CSS px.
    private static Layout.Rect ContentRegion(SvgImage image, RectangleF region, Layout.Size content)
    {
        var (transform, _) = image.ViewportOf((float)content.Width, (float)content.Height, 1f);
        var mapped = SvgRenderer.TransformBounds(region, transform);
        return new Layout.Rect(Math.Floor(mapped.Left), Math.Floor(mapped.Top), Math.Ceiling(mapped.Right) - Math.Floor(mapped.Left),
            Math.Ceiling(mapped.Bottom) - Math.Floor(mapped.Top));
    }

    // Reads one element's attributes and style again. A change to a paint
    // property its children inherit also reads its children again, since each
    // declares only what differs from its parent.
    private bool SyncOne(Element svg, Element element, Func<Element, ComputedStyle> styleOf, Queue<Element> pending, HashSet<Element> seen)
    {
        if (!element.IsConnected || !ReferenceEquals(OutermostSvg(element), svg))
        {
            return false;
        }

        var parentElement = ReferenceEquals(element, svg) ? null : element.ParentElement;
        Entry? parentEntry = null;
        if (parentElement is not null && !_nodes.TryGetValue(parentElement, out parentEntry))
        {
            return SyncChildList(svg, parentElement, styleOf);
        }

        if (!_nodes.TryGetValue(element, out var entry) || !ReferenceEquals(entry.Node.Parent, parentEntry?.Node)
            || !SvgNodeAttributes.Fits(entry.Node, element.LocalName, parentEntry?.Node))
        {
            return parentElement is not null && SyncChildList(svg, parentElement, styleOf);
        }

        var node = entry.Node;
        var style = styleOf(element);
        var parentStyle = parentElement is null ? null : styleOf(parentElement);
        var before = entry.Style;
        entry.Style = style;
        entry.ParentStyle = parentStyle;
        node.PointerEvents = PointerEventsOf(style);
        entry.Reference = (element.GetAttribute("href") ?? element.GetAttributeNS("http://www.w3.org/1999/xlink", "href")) is ['#', .. var id] ? id : null;
        if (entry.Reference is { } target)
        {
            _hrefTargets.Add(target);
        }

        var changed = SyncAttributes(element, entry, Declarations(element, style, parentStyle), before);
        if (changed)
        {
            node.ForgetBounds();
        }

        if (!ReferenceEquals(before, style) && InheritedPaintDiffers(before, style))
        {
            for (var child = element.FirstElementChild; child is not null; child = child.NextElementSibling)
            {
                if (seen.Add(child))
                {
                    pending.Enqueue(child);
                }
            }
        }

        return changed;
    }

    // currentcolor in a child's declarations resolves against the color it inherits.
    private static bool InheritedPaintDiffers(ComputedStyle before, ComputedStyle after)
    {
        if (!Equals(before.GetColor(PropertyId.Color), after.GetColor(PropertyId.Color)))
        {
            return true;
        }

        foreach (var (id, _) in s_paintProperties)
        {
            if (PropertyRegistry.Inherits(id) && !Equals(before.Get(id), after.Get(id)))
            {
                return true;
            }
        }

        return false;
    }

    // Reads the children of parent again: a child new to it builds its node
    // and subtree, and the others keep theirs.
    private bool SyncChildList(Element svg, Element parent, Func<Element, ComputedStyle> styleOf)
    {
        if (!parent.IsConnected || !ReferenceEquals(OutermostSvg(parent), svg))
        {
            return false;
        }

        // Children of an element with no node yet arrive with its ancestor's.
        Entry? entry;
        while (!_nodes.TryGetValue(parent, out entry))
        {
            if (ReferenceEquals(parent, svg) || parent.ParentElement is not { } up)
            {
                return false;
            }

            parent = up;
        }

        var node = entry.Node;
        var style = styleOf(parent);
        var changed = false;
        var children = new List<SvgNode>();
        for (var child = parent.FirstChild; child is not null; child = child.NextSibling)
        {
            switch (child)
            {
                case Element { LocalName: "style" }:
                    break;
                case Element childElement:
                    if (_nodes.TryGetValue(childElement, out var kept) && ReferenceEquals(kept.Node.Parent, node)
                        && SvgNodeAttributes.Fits(kept.Node, childElement.LocalName, node))
                    {
                        children.Add(kept.Node);
                        break;
                    }

                    changed |= SyncElement(childElement, styleOf, style, node, out var childEntry);
                    if (childEntry is not null)
                    {
                        children.Add(childEntry.Node);
                    }

                    break;
                case Text text when node is SvgNode.Text or SvgNode.TextSpan:
                    var chunk = _texts.GetValue(text, static t => new SvgNode.TextChunk(t.Data));
                    if (chunk.Data != text.Data)
                    {
                        chunk.Data = text.Data;
                        _change?.Full();
                        changed = true;
                    }

                    children.Add(chunk);
                    break;
            }
        }

        if (!node.HasChildren(children))
        {
            node.SetChildren(children);
            node.ForgetBounds();
            _change?.Full();
            changed = true;
        }

        return changed;
    }

    /// <summary>The style an element had at its last sync, or null when no
    /// sync has reached it.</summary>
    public ComputedStyle? LastStyle(Element element)
        => _nodes.TryGetValue(element, out var entry) ? entry.Style : null;

    /// <summary>
    /// The element of the inline <paramref name="svg"/> under the point
    /// <paramref name="x"/>, <paramref name="y"/> of its content box, which is
    /// <paramref name="width"/> x <paramref name="height"/> CSS px, by each
    /// shape's <c>pointer-events</c>, fill rule, stroke, transforms and clips.
    /// A hit inside a <c>&lt;use&gt;</c> instance is the <c>use</c> element.
    /// Null when no shape is hit or no sync has reached the svg.
    /// </summary>
    public Element? HitTest(Element svg, double x, double y, double width, double height)
    {
        ArgumentNullException.ThrowIfNull(svg);
        if (!_images.TryGetValue(svg, out var image) || !(width > 0) || !(height > 0))
        {
            return null;
        }

        var (transform, viewport) = image.ViewportOf((float)width, (float)height, 1f);
        return SvgRenderer.HitTest(image.Root, image.RootStyle, image.Refs, transform, viewport, new Vector2((float)x, (float)y), all: null)?.Element;
    }

    /// <summary>Every element <see cref="HitTest"/> could return at the
    /// point, topmost first.</summary>
    public IReadOnlyList<Element> HitTestAll(Element svg, double x, double y, double width, double height)
    {
        ArgumentNullException.ThrowIfNull(svg);
        if (!_images.TryGetValue(svg, out var image) || !(width > 0) || !(height > 0))
        {
            return [];
        }

        var (transform, viewport) = image.ViewportOf((float)width, (float)height, 1f);
        var nodes = new List<SvgNode>();
        SvgRenderer.HitTest(image.Root, image.RootStyle, image.Refs, transform, viewport, new Vector2((float)x, (float)y), nodes);
        var hits = new List<Element>(nodes.Count);
        foreach (var node in nodes)
        {
            if (node.Element is { } element)
            {
                hits.Add(element);
            }
        }

        return hits;
    }

    // Non-rendered subtrees can skip scene updates, so read the current shape directly.
    public static SvgElementGeometry? UnrenderedOutline(SvgGeometryElement element, ComputedStyle style, Vector2? viewport)
    {
        ArgumentNullException.ThrowIfNull(element);
        ArgumentNullException.ThrowIfNull(style);
        if (SvgNodeAttributes.Create(element.LocalName, null, element) is not SvgNode.Shape shape)
        {
            return null;
        }

        string? Attr(string name) => AttributeOf(element, name);
        SvgNodeAttributes.Read(shape, element.LocalName, Attr, style);
        if (shape.Geometry.UsesViewport && viewport is null)
        {
            return null;
        }

        SvgMarkupTree.Present(shape, element.LocalName, Attr, Declarations(element, style, null), sheet: null);
        return new SvgElementGeometry(OutermostSvg(element) ?? element, default, Matrix3x2.Identity, Matrix3x2.Identity,
            shape.PathFor(viewport.GetValueOrDefault()), IsKeyword(style.Get(PropertyId.FillRule), "evenodd"), StrokeWidthOf(style))
        {
            Shape = shape,
            Pen = shape.InPlaceStyle(new SvgStyle()),
        };
    }

    /// <summary>
    /// The geometry of <paramref name="element"/>, a descendant of an inline
    /// svg whose content box is <paramref name="width"/> x
    /// <paramref name="height"/> CSS px. Null when the requested geometry is unavailable.
    /// </summary>
    public SvgElementGeometry? Geometry(Element element, double width, double height, SvgGeometryQuery query)
    {
        ArgumentNullException.ThrowIfNull(element);
        if (OutermostSvg(element) is not { } svg
            || !_images.TryGetValue(svg, out var image)
            || !_nodes.TryGetValue(element, out var entry)
            || !ReferenceEquals(entry.Node.Root, image.Root)
            || !Rendered(entry.Node, query))
        {
            return null;
        }

        var (viewportTransform, viewport) = image.ViewportOf((float)width, (float)height, 1f);
        var node = entry.Node;
        var (toViewport, localSize) = SvgRenderer.ChainTransform(node, viewportTransform, viewport);
        var box = SvgRenderer.ObjectBoundingBox(node, localSize, depth: 0) ?? default;
        var path = SvgRenderer.ShapePath(node, localSize);
        var style = entry.Style;
        return new SvgElementGeometry(svg, new Layout.Rect(box.X, box.Y, box.Width, box.Height), toViewport,
            ToNearestViewport(node, toViewport, viewportTransform, viewport), path,
            IsKeyword(style.Get(PropertyId.FillRule), "evenodd"), StrokeWidthOf(style))
        {
            Shape = node as SvgNode.Shape,
            Pen = node.InPlaceStyle(image.RootStyle),
        };
    }

    // [Spec] SVG 2 §4.4.2 getCTM: the matrix ends in the space of the
    // closest ancestor viewport element, including that ancestor's own
    // transform, so its placement in its parent counts too.
    private static Matrix3x2 ToNearestViewport(SvgNode node, Matrix3x2 toViewport, Matrix3x2 viewportTransform, Vector2 viewport)
    {
        var nearest = node.Parent;
        while (nearest is not null and not (SvgNode.Viewport or SvgNode.OuterSvg))
        {
            nearest = nearest.Parent;
        }

        if (nearest?.Parent is not { } placedIn
            || !Matrix3x2.Invert(SvgRenderer.ChainTransform(placedIn, viewportTransform, viewport).Transform, out var inverse))
        {
            return toViewport;
        }

        return toViewport * inverse;
    }

    /// <summary>The outermost svg element at or above <paramref name="element"/>, or null outside svg.</summary>
    public static Element? OutermostSvg(Element element)
    {
        ArgumentNullException.ThrowIfNull(element);
        Element? svg = null;
        for (Element? current = element; current is { Namespace: Dom.Svg.SvgElement.SvgNamespace }; current = current.ParentElement)
        {
            if (current.LocalName == "svg")
            {
                svg = current;
            }
        }

        return svg;
    }

    // How far the painted stroke reaches past the outline, in user units: a
    // miter join reaches miterlimit half stroke widths, and squares and
    // round caps and joins reach less.
    private static float StrokeReachOf(ComputedStyle style)
    {
        var miter = style.Get(PropertyId.StrokeMiterlimit) is CssNumber number ? (float)number.Value : 4f;
        return (MathF.Max(4f, miter) * StrokeWidthOf(style) / 2f) + 1f;
    }

    // In user units; a percentage counts as 1.
    private static float StrokeWidthOf(ComputedStyle style) => style.Get(PropertyId.StrokeWidth) switch
    {
        CssLength { Unit: CssLengthUnit.Px } length => (float)length.Value,
        CssNumber number => (float)number.Value,
        _ => 1f,
    };

    private bool Rendered(SvgNode node, SvgGeometryQuery query)
    {
        for (var current = node; current is not null; current = current.Parent)
        {
            // SVG 2 §3.2: definitions have geometry but no CSSOM View client rectangles.
            if (query == SvgGeometryQuery.LayoutBox && current is SvgNode.Group { Kind: SvgGroupKind.Defs or SvgGroupKind.Symbol }
                or SvgNode.PaintServer or SvgNode.Mask or SvgNode.Marker or SvgNode.Filter or SvgNode.ClipPath)
            {
                return false;
            }

            if (current.Element is not { } element || !_nodes.TryGetValue(element, out var entry)
                || IsKeyword(entry.Style.Get(PropertyId.Display), "none"))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// The render node of <paramref name="element"/>: the synced one, or for
    /// an svg no layout has reached, one read from its markup without the
    /// cascade. Null for an element that makes no node.
    /// </summary>
    internal SvgNode? NodeOrMarkup(Element element)
        => _nodes.TryGetValue(element, out var entry) ? entry.Node : FromMarkup(element, parent: null);

    /// <summary>References that resolve through <see cref="NodeOrMarkup"/>.</summary>
    internal ISvgReferences LooseReferences => new Loose(this);

    private static SvgNode? FromMarkup(Element element, SvgNode? parent)
    {
        if (SvgNodeAttributes.Create(element.LocalName, parent, element) is not { } node)
        {
            return null;
        }

        string? Attr(string name) => AttributeOf(element, name);
        SvgNodeAttributes.Read(node, element.LocalName, Attr, style: null);
        SvgMarkupTree.Present(node, element.LocalName, Attr, element.GetAttribute("style"), sheet: null);
        foreach (var child in element.Children)
        {
            if (FromMarkup(child, node) is { } childNode)
            {
                node.AddChild(childNode);
            }
        }

        return node;
    }

    // The tree node of the element with this id anywhere in the document,
    // brought into the tree first when its svg has not been synced.
    private SvgNode? Resolve(string id)
    {
        if (_document.GetElementById(id) is not { } element)
        {
            return null;
        }

        if (_nodes.TryGetValue(element, out var known))
        {
            return known.Node;
        }

        if (_styleOf is not { } styleOf)
        {
            return null;
        }

        var root = element;
        while (root.ParentElement is { Namespace: Dom.Svg.SvgElement.SvgNamespace } parentElement)
        {
            root = parentElement;
        }

        SyncElement(root, styleOf, parentStyle: null, parent: null, out _);
        _unlaidRoots.Add(root);
        return _nodes.TryGetValue(element, out var synced) ? synced.Node : null;
    }

    // An attribute by local name, ignoring case and namespace declarations;
    // xlink:href reads as href.
    private static string? AttributeOf(Element element, string localName)
    {
        foreach (var attribute in element.Attributes)
        {
            if (attribute.Prefix == "xmlns" || attribute.LocalName == "xmlns")
            {
                continue;
            }

            if (attribute.LocalName.Equals(localName, StringComparison.OrdinalIgnoreCase))
            {
                return attribute.Value;
            }
        }

        return null;
    }

    private bool SyncElement(Element element, Func<Element, ComputedStyle> styleOf, ComputedStyle? parentStyle, SvgNode? parent, out Entry? entry)
    {
        if (!_nodes.TryGetValue(element, out entry) || !SvgNodeAttributes.Fits(entry.Node, element.LocalName, parent))
        {
            if (SvgNodeAttributes.Create(element.LocalName, parent, element) is not { } fresh)
            {
                entry = null;
                return false;
            }

            entry = new Entry(fresh, styleOf(element));
            _nodes.AddOrUpdate(element, entry);
            _change?.Full();
        }

        var node = entry.Node;
        var style = styleOf(element);
        var before = entry.Style;
        entry.Style = style;
        node.PointerEvents = PointerEventsOf(style);

        // With no DOM change since the last sync, the attributes and child
        // list still match, and the styles decide whether anything else did.
        var domVersion = element.OwnerDocument?.MutationVersion ?? -1;
        if (entry.DomVersion != domVersion)
        {
            entry.Reference = (element.GetAttribute("href") ?? element.GetAttributeNS("http://www.w3.org/1999/xlink", "href")) is ['#', .. var id]
                ? id
                : null;
        }

        if (entry.Reference is { } target)
        {
            _hrefTargets.Add(target);
        }

        if (node is not SvgNode.Image && entry.DomVersion == domVersion && ReferenceEquals(before, style) && ReferenceEquals(entry.ParentStyle, parentStyle))
        {
            var childChanged = false;
            foreach (var child in node.Children)
            {
                if (child.Element is { } childElement)
                {
                    childChanged |= SyncElement(childElement, styleOf, style, node, out _);
                }
            }

            return childChanged;
        }

        entry.DomVersion = domVersion;
        entry.ParentStyle = parentStyle;
        var changed = SyncAttributes(element, entry, Declarations(element, style, parentStyle), before);
        if (changed)
        {
            node.ForgetBounds();
        }

        var children = new List<SvgNode>();
        for (var child = element.FirstChild; child is not null; child = child.NextSibling)
        {
            switch (child)
            {
                // The document cascade already applied it.
                case Element { LocalName: "style" }:
                    break;
                case Element childElement:
                    changed |= SyncElement(childElement, styleOf, style, node, out var childEntry);
                    if (childEntry is not null)
                    {
                        children.Add(childEntry.Node);
                    }

                    break;
                case Text text when node is SvgNode.Text or SvgNode.TextSpan:
                    var chunk = _texts.GetValue(text, static t => new SvgNode.TextChunk(t.Data));
                    if (chunk.Data != text.Data)
                    {
                        chunk.Data = text.Data;
                        _change?.Full();
                        changed = true;
                    }

                    children.Add(chunk);
                    break;
            }
        }

        if (!node.HasChildren(children))
        {
            node.SetChildren(children);
            node.ForgetBounds();
            _change?.Full();
            changed = true;
        }

        return changed;
    }

    private static SvgPointerEvents PointerEventsOf(ComputedStyle style)
        => style.Get(PropertyId.PointerEvents) is CssKeyword { Name: var keyword }
            ? keyword.ToLowerInvariant() switch
            {
                "visiblefill" => SvgPointerEvents.VisibleFill,
                "visiblestroke" => SvgPointerEvents.VisibleStroke,
                "visible" => SvgPointerEvents.Visible,
                "painted" => SvgPointerEvents.Painted,
                "fill" => SvgPointerEvents.Fill,
                "stroke" => SvgPointerEvents.Stroke,
                "all" => SvgPointerEvents.All,
                "bounding-box" => SvgPointerEvents.BoundingBox,
                "none" => SvgPointerEvents.None,
                _ => SvgPointerEvents.VisiblePainted,
            }
            : SvgPointerEvents.VisiblePainted;

    // Reads the node's own fields again when its attributes or declarations changed.
    private bool SyncAttributes(Element element, Entry entry, string? declarations, ComputedStyle before)
    {
        var attributes = element.Attributes;
        var same = declarations == entry.Declarations && attributes.Count == entry.Attributes.Length;
        if (entry.Node is SvgNode.Image image)
        {
            // A load can replace the current frame without a DOM or style mutation.
            var source = HtmlImageElements.CurrentImage(element)?.Image;
            var frame = source switch
            {
                AnimatedImage animated => animated.Current,
                SvgImage svg => svg.ForImageElement(),
                _ => source,
            };
            if (!ReferenceEquals(frame, image.Source))
            {
                image.Source = frame;
                _change?.Full();
                same = false;
            }

            same &= Equals(entry.Style.Get(PropertyId.ObjectFit), before.Get(PropertyId.ObjectFit))
                && Equals(entry.Style.Get(PropertyId.ObjectPosition), before.Get(PropertyId.ObjectPosition))
                && Equals(entry.Style.Get(PropertyId.OverflowX), before.Get(PropertyId.OverflowX));
        }

        if (same && !ReferenceEquals(entry.Style, before))
        {
            foreach (var (_, id) in StyleEngine.SvgGeometryProperties(element))
            {
                if (!Equals(entry.Style.Get(id), before.Get(id)))
                {
                    same = false;
                    break;
                }
            }
        }

        for (var i = 0; same && i < attributes.Count; i++)
        {
            same = attributes[i].Name == entry.Attributes[i].Name && attributes[i].Value == entry.Attributes[i].Value;
        }

        if (same)
        {
            return false;
        }

        var snapshot = new (string Name, string Value)[attributes.Count];
        for (var i = 0; i < attributes.Count; i++)
        {
            snapshot[i] = (attributes[i].Name, attributes[i].Value);
        }

        var node = entry.Node;
        _change?.Before(node, StrokeReachOf(before));
        entry.Attributes = snapshot;
        entry.Declarations = declarations;
        string? Attr(string name) => name == "style" ? null : AttributeOf(element, name);
        SvgNodeAttributes.Read(node, element.LocalName, Attr, entry.Style);
        SvgMarkupTree.Present(node, element.LocalName, Attr, declarations, sheet: null);
        node.Perspective = entry.Style.Get(PropertyId.Perspective) is CssLength depth
            ? (TransformContext.ToPx(depth), entry.Style.Get(PropertyId.PerspectiveOrigin)) : null;
        return true;
    }

    /// <summary>
    /// The authored style followed by each computed property the renderer
    /// could otherwise get wrong: one the element sets itself, or one whose
    /// value differs from what the renderer inherits or defaults to. An
    /// inherited value stays implicit, so a <c>&lt;use&gt;</c> instance still
    /// passes its own paint to the shapes it references. Null when there is
    /// none.
    /// </summary>
    private static string? Declarations(Element element, ComputedStyle style, ComputedStyle? parentStyle)
    {
        var authored = element.GetAttribute("style");
        var text = new StringBuilder(authored);
        foreach (var (id, name) in s_paintProperties)
        {
            var value = style.Get(id);
            var unset = PropertyRegistry.Inherits(id) && parentStyle is not null
                ? Equals(value, parentStyle.Get(id))
                : Equals(value, PropertyRegistry.InitialValue(id));
            if (unset && authored is null && !element.HasAttribute(name))
            {
                continue;
            }

            // The renderer hides on display none alone.
            if (id == PropertyId.Display && !IsKeyword(value, "none"))
            {
                continue;
            }

            Append(text, name, ValueText(id, value, style));
        }

        // CSS Transforms 1 §7 and CSS Transforms 2 §5: the cascade folds the
        // transform attribute in as a presentation attribute, so the computed
        // value, none included, replaces it. The individual properties,
        // origin and reference box apply alongside it.
        var transform = style.Get(PropertyId.Transform);
        var translate = style.Get(PropertyId.Translate);
        var rotate = style.Get(PropertyId.Rotate);
        var scale = style.Get(PropertyId.Scale);
        var hasTransform = TransformParser.AsList(transform) is not null || element.HasAttribute("transform");
        var hasIndividual = TransformParser.AsTranslate(translate) is not null
            || TransformParser.AsRotate(rotate) is not null
            || TransformParser.AsScale(scale) is not null;
        if (parentStyle is null)
        {
            // The outermost svg's transform moves its CSS box, which carries the drawing.
            if (authored is not null || element.HasAttribute("transform"))
            {
                Append(text, "transform", "none");
            }
        }
        else if (hasTransform || hasIndividual || element.HasAttribute("transform-origin") || element.HasAttribute("transform-box"))
        {
            if (hasTransform)
            {
                Append(text, "transform", ComputedStyle.ToCssText(transform));
            }

            if (TransformParser.AsTranslate(translate) is not null)
            {
                Append(text, "translate", ComputedStyle.ToCssText(translate));
            }

            if (TransformParser.AsRotate(rotate) is not null)
            {
                Append(text, "rotate", ComputedStyle.ToCssText(rotate));
            }

            if (TransformParser.AsScale(scale) is not null)
            {
                Append(text, "scale", ComputedStyle.ToCssText(scale));
            }

            // The UA rule gives SVG descendants transform-origin 0 0. The
            // presentation attribute must still win over that default.
            var origin = style.Get(PropertyId.TransformOrigin);
            if (!element.HasAttribute("transform-origin") || !IsZeroOrigin(origin))
            {
                Append(text, "transform-origin", ComputedStyle.ToCssText(origin));
            }

            var box = style.Get(PropertyId.TransformBox);
            if (!element.HasAttribute("transform-box") || !IsKeyword(box, "view-box"))
            {
                Append(text, "transform-box", ComputedStyle.ToCssText(box));
            }
        }

        return text.Length == 0 ? null : text.ToString();
    }

    private static void Append(StringBuilder text, string name, string value)
        => text.Append(';').Append(name).Append(':').Append(value);

    // currentColor resolves against the element's own color, which the
    // renderer does not know when a style sheet sets it. The renderer reads
    // an opacity as a number.
    private static string ValueText(PropertyId id, CssValue value, ComputedStyle style)
        => value switch
        {
            CssKeyword { Name: var name } when name.Equals("currentColor", StringComparison.OrdinalIgnoreCase)
                => ComputedStyle.ToCssText(style.GetColor(PropertyId.Color)),
            CssPercentage { Value: var percent } when id is PropertyId.Opacity or PropertyId.FillOpacity
                or PropertyId.StrokeOpacity or PropertyId.StopOpacity or PropertyId.FloodOpacity
                => (percent / 100).ToString(System.Globalization.CultureInfo.InvariantCulture),
            _ => ComputedStyle.ToCssText(value),
        };

    private static bool IsKeyword(CssValue value, string name)
        => value is CssKeyword { Name: var keyword } && keyword.Equals(name, StringComparison.OrdinalIgnoreCase);

    private static bool IsZeroOrigin(CssValue value)
    {
        var (x, y, _) = TransformOrigin.Resolve(value, 1, 1);
        return x == 0 && y == 0;
    }

    private sealed class Entry(SvgNode node, ComputedStyle style)
    {
        public SvgNode Node { get; } = node;

        public ComputedStyle Style { get; set; } = style;

        public ComputedStyle? ParentStyle { get; set; }

        /// <summary>The document's mutation version at the last full sync; -2 before it.</summary>
        public int DomVersion { get; set; } = -2;

        /// <summary>The id a same-document href names.</summary>
        public string? Reference { get; set; }

        /// <summary>The attributes the node's fields were last read from.</summary>
        public (string Name, string Value)[] Attributes { get; set; } = [];

        /// <summary>The declarations the node's style was last read from.</summary>
        public string? Declarations { get; set; }
    }

    // The change one Sync makes to an existing image: the shapes whose
    // attributes changed with their bounds before, or a change that redraws
    // everything.
    private sealed class Change(SvgImage? image, HashSet<string> referenced)
    {
        private readonly List<(SvgNode Node, RectangleF Before, float Pad)> _shapes = [];
        private bool _full = image is null;

        public void Full() => _full = true;

        public void Before(SvgNode node, float strokeReach)
        {
            if (_full)
            {
                return;
            }

            if (node is not SvgNode.Shape || node.InResource || node.NonScalingStroke
                || image!.RootBounds(node, strokeReach) is not { } before)
            {
                _full = true;
                return;
            }

            _shapes.Add((node, before, strokeReach));
        }

        /// <summary>The root user space region the change can touch, or null to redraw everything.</summary>
        public RectangleF? Region()
        {
            if (_full)
            {
                return null;
            }

            var region = RectangleF.Empty;
            foreach (var (node, before, pad) in _shapes)
            {
                for (var current = node; current is not null && referenced.Count > 0; current = current.Parent)
                {
                    if (current.Id is { } id && referenced.Contains(id))
                    {
                        return null;
                    }
                }

                if (node.NonScalingStroke || image!.RootBounds(node, MathF.Max(pad, StrokeReachAfter(node))) is not { } after)
                {
                    return null;
                }

                region = Union(Union(region, before), after);
            }

            return region;
        }

        private static float StrokeReachAfter(SvgNode node)
            => node.Element is { OwnerDocument: { } document } element && For(document)._nodes.TryGetValue(element, out var synced)
                ? StrokeReachOf(synced.Style)
                : 1f;

        private static RectangleF Union(RectangleF a, RectangleF b)
            => a.IsEmpty ? b : b.IsEmpty ? a : RectangleF.Union(a, b);
    }

    // The document-wide ids an image renders with. A hit outside the
    // image's own svg marks the image as one that other svgs can change.
    private sealed class References(InlineSvgScene scene, SvgNode root) : ISvgReferences
    {
        public SvgImage? Owner { get; set; }

        public SvgNode? ElementById(string id)
        {
            var node = scene.Resolve(id);
            if (node is not null && Owner is { } owner && node.Root is var other && !ReferenceEquals(other, root))
            {
                owner.ReachesOtherSvgs = true;
                scene._dependents.GetOrCreateValue(other).Add(owner);
            }

            return node;
        }

        public SvgNode.PaintServer? PaintServerById(string id) => ElementById(id) as SvgNode.PaintServer;
    }

    private sealed class Loose(InlineSvgScene scene) : ISvgReferences
    {
        public SvgNode? ElementById(string id)
            => scene._document.GetElementById(id) is { } element ? scene.NodeOrMarkup(element) : null;

        public SvgNode.PaintServer? PaintServerById(string id) => ElementById(id) as SvgNode.PaintServer;
    }
}

/// <summary>
/// The geometry of an element inside an inline svg. <see cref="BoundingBox"/>
/// is in the element's user space (SVG 2 §8.10); <see cref="UserToSvg"/> maps
/// that space to the content box of <see cref="Svg"/>, in CSS px, and
/// <see cref="UserToNearestViewport"/> to the space the nearest ancestor
/// svg is placed in.
/// <see cref="Path"/> is null for an element that is not a shape.
/// <see cref="StrokeWidth"/> is in user units.
/// </summary>
public sealed record SvgElementGeometry(
    Element Svg, Layout.Rect BoundingBox, Matrix3x2 UserToSvg, Matrix3x2 UserToNearestViewport, SixLabors.ImageSharp.Drawing.IPath? Path, bool EvenOdd, float StrokeWidth)
{
    /// <summary>The length of the outline; 0 for an element that is not a shape.</summary>
    public double TotalLength => Path is null ? 0 : SvgRenderer.OutlineLength(Path);

    /// <summary>The outline point <paramref name="distance"/> along it, clamped to the outline.</summary>
    public Vector2? PointAtLength(double distance)
    {
        if (Path is not null && SvgRenderer.PointAlong(Path, distance) is { } point)
        {
            return point;
        }

        return Shape?.Geometry is SvgGeometry.PathData data ? data.Start : null;
    }

    /// <summary>True when the user-space point is in the fill area by the fill rule.</summary>
    public bool IsPointInFill(double x, double y)
        => Path is not null && SvgRenderer.FillContains(Path, EvenOdd, new Vector2((float)x, (float)y));

    /// <summary>
    /// [Spec] SVG 2 §13.5: true when the user-space point is in the stroke
    /// area, with the element's width, caps, joins, miter limit and dashes:
    /// the area pointer hit testing uses.
    /// </summary>
    public bool IsPointInStroke(double x, double y)
        => Path is not null && Shape is { } shape && Pen is { StrokeWidth: > 0 } pen
            && shape.StrokeRegion(Path, pen).Contains((float)x, (float)y);

    // The shape and resolved style the stroke area comes from.
    internal SvgNode.Shape? Shape { get; init; }

    internal SvgStyle? Pen { get; init; }

    /// <summary>The bounding box mapped into the svg's content box, as axis-aligned bounds.</summary>
    public Layout.Rect Bounds
    {
        get
        {
            var b = BoundingBox;
            Span<Vector2> corners =
            [
                Vector2.Transform(new Vector2((float)b.X, (float)b.Y), UserToSvg),
                Vector2.Transform(new Vector2((float)(b.X + b.Width), (float)b.Y), UserToSvg),
                Vector2.Transform(new Vector2((float)b.X, (float)(b.Y + b.Height)), UserToSvg),
                Vector2.Transform(new Vector2((float)(b.X + b.Width), (float)(b.Y + b.Height)), UserToSvg),
            ];
            float left = float.MaxValue, top = float.MaxValue, right = float.MinValue, bottom = float.MinValue;
            foreach (var c in corners)
            {
                left = Math.Min(left, c.X);
                top = Math.Min(top, c.Y);
                right = Math.Max(right, c.X);
                bottom = Math.Max(bottom, c.Y);
            }

            return new Layout.Rect(left, top, right - left, bottom - top);
        }
    }
}
