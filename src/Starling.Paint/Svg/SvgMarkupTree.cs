// SPDX-License-Identifier: Apache-2.0
using System.Xml.Linq;
using Starling.Css.Transforms;

namespace Starling.Paint.Svg;

/// <summary>Finds the nodes that <c>url(#id)</c> and <c>href</c> name.</summary>
internal interface ISvgReferences
{
    /// <summary>The first element with the id, or null.</summary>
    SvgNode? ElementById(string id);

    /// <summary>The first gradient or pattern with the id, or null.</summary>
    SvgNode.PaintServer? PaintServerById(string id);
}

/// <summary>
/// The render tree of an SVG document used as an image: <c>&lt;img&gt;</c>,
/// CSS images and <c>data:</c> URLs. Its <c>&lt;style&gt;</c> rules,
/// presentation attributes and <c>style</c> attributes are parsed once,
/// here.
/// </summary>
internal sealed class SvgMarkupTree : ISvgReferences
{
    // In the order each applies, so a later one wins; color first, so currentColor reads it.
    private static readonly string[] s_presentationAttributes =
    [
        "color", "fill", "stroke", "stroke-width", "fill-rule", "opacity", "fill-opacity", "stroke-opacity",
        "stroke-dasharray", "stroke-dashoffset", "stroke-linecap", "stroke-linejoin", "stroke-miterlimit",
        "display", "visibility", "paint-order", "mix-blend-mode", "marker-start", "marker-mid", "marker-end", "marker",
    ];

    private readonly Dictionary<string, SvgNode> _byId = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SvgNode.PaintServer> _servers = new(StringComparer.Ordinal);

    private SvgMarkupTree(SvgNode root)
    {
        Root = root;
    }

    public SvgNode Root { get; private set; }

    public SvgNode? ElementById(string id) => _byId.GetValueOrDefault(id);

    public SvgNode.PaintServer? PaintServerById(string id) => _servers.GetValueOrDefault(id);

    /// <summary>The tree of the document whose root element is <paramref name="root"/>.</summary>
    public static SvgMarkupTree Build(XElement root)
    {
        var sheet = new SvgStyleSheet();
        foreach (var style in root.Descendants())
        {
            if (style.Name.LocalName.Equals("style", StringComparison.OrdinalIgnoreCase))
            {
                sheet.AddCss(style.Value);
            }
        }

        var tree = new SvgMarkupTree(null!);
        tree.Root = tree.Build(root, parent: null, sheet)!;
        return tree;
    }

    private SvgNode? Build(XElement element, SvgNode? parent, SvgStyleSheet sheet)
    {
        var name = element.Name.LocalName;
        if (SvgNodeAttributes.Create(name, parent, element: null) is not { } node)
        {
            return null;
        }

        string? Attr(string localName) => Attribute(element, localName);
        SvgNodeAttributes.Read(node, name, Attr, style: null);
        if (node.Id is { } id)
        {
            _byId.TryAdd(id, node);
            if (node is SvgNode.PaintServer server)
            {
                _servers.TryAdd(id, server);
            }
        }

        Present(node, name, Attr, Attr("style"), sheet);
        foreach (var child in element.Nodes())
        {
            switch (child)
            {
                case XElement childElement when Build(childElement, node, sheet) is { } childNode:
                    node.AddChild(childNode);
                    break;
                case XText text when node is SvgNode.Text or SvgNode.TextSpan:
                    node.AddChild(new SvgNode.TextChunk(text.Value));
                    break;
            }
        }

        return node;
    }

    /// <summary>
    /// Sets the presentation fields of <paramref name="node"/>: its declared
    /// style from presentation attributes, <paramref name="sheet"/> rules and
    /// then the <paramref name="style"/> declarations, which win; and the
    /// properties read straight from the style declaration or else the
    /// attribute, through <paramref name="attr"/>.
    /// </summary>
    internal static void Present(SvgNode node, string name, Func<string, string?> attr, string? style, SvgStyleSheet? sheet)
    {
        var declared = new SvgStyleDelta();
        foreach (var attribute in s_presentationAttributes)
        {
            if (attr(attribute) is { } value)
            {
                declared.Declare(attribute, value);
            }
        }

        if (sheet is { IsEmpty: false })
        {
            sheet.Apply(declared, name, attr("class"), node.Id);
        }

        declared.DeclareAll(style);
        node.Declared = declared;

        string? Inline(string property) => StyleDeclaration(style, property) ?? attr(property);
        node.NonScalingStroke = Inline("vector-effect")?.Trim().Equals("non-scaling-stroke", StringComparison.OrdinalIgnoreCase) == true;
        node.Transform = Transform(StyleDeclaration(style, "transform"), attr("transform"));
        node.TransformOrigin = SvgElementTransform.ParseOrigin(Inline("transform-origin"));
        node.TransformBox = TransformBoxOf(Inline("transform-box"));
        node.Translate = TransformParser.AsTranslate(SvgElementTransform.ParseValue(StyleDeclaration(style, "translate")));
        node.Rotate = TransformParser.AsRotate(SvgElementTransform.ParseValue(StyleDeclaration(style, "rotate")));
        node.Scale = TransformParser.AsScale(SvgElementTransform.ParseValue(StyleDeclaration(style, "scale")));
        node.ClipPathRef = UrlReference(Inline("clip-path"));
        node.MaskRef = UrlReference(Inline("mask"));
        node.FilterRef = UrlReference(Inline("filter"));
        node.ClipEvenOdd = Inline("clip-rule")?.Trim().ToLowerInvariant() switch
        {
            "evenodd" => true,
            "nonzero" => false,
            _ => null,
        };
        node.FontFamily = Inline("font-family");
        node.FontSize = SvgLength.ParseNumber(Inline("font-size"));
        if (node is SvgNode.Stop stop)
        {
            SvgNodeAttributes.SetStopColor(stop, Inline("stop-color"), Inline("stop-opacity"));
        }
    }

    /// <summary>
    /// CSS Transforms 1 §7: a <c>transform</c> in the style attribute
    /// overrides the attribute, and <c>none</c> removes it.
    /// </summary>
    internal static SvgTransform Transform(string? css, string? attribute)
    {
        var value = SvgElementTransform.ParseValue(css);
        if (value is not null && TransformParser.IsNone(value))
        {
            return SvgTransform.None.Instance;
        }

        if (value is not null && TransformParser.TryParseList(value, out var list))
        {
            return new SvgTransform.Css(list);
        }

        var matrix = SvgElementTransform.ParseAttribute(attribute);
        return matrix.IsIdentity ? SvgTransform.None.Instance : new SvgTransform.Attribute(matrix);
    }

    /// <summary>The reference box a <c>transform-box</c> keyword selects for an SVG element.</summary>
    internal static SvgTransformBox TransformBoxOf(string? value)
        => value?.Trim().ToLowerInvariant() switch
        {
            "fill-box" or "content-box" => SvgTransformBox.FillBox,
            "stroke-box" or "border-box" => SvgTransformBox.StrokeBox,
            _ => SvgTransformBox.ViewBox,
        };

    /// <summary>The fragment id of a <c>url(#id)</c>, or null.</summary>
    internal static string? UrlReference(string? value)
        => value is not null && SvgStyleDelta.TryFuncIri(value, out var id, out _) ? id : null;

    /// <summary>An attribute by local name, ignoring case and namespace.</summary>
    internal static string? Attribute(XElement element, string localName)
    {
        foreach (var a in element.Attributes())
        {
            if (a.Name.LocalName.Equals(localName, StringComparison.OrdinalIgnoreCase))
            {
                return a.Value;
            }
        }

        return null;
    }

    // CSS Syntax 3 §5.4.4: the last declaration of a property wins.
    private static string? StyleDeclaration(string? style, string property)
    {
        if (style is null)
        {
            return null;
        }

        string? value = null;
        foreach (var decl in style.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int colon = decl.IndexOf(':');
            if (colon > 0 && decl.AsSpan(0, colon).Trim().Equals(property, StringComparison.OrdinalIgnoreCase))
            {
                value = decl[(colon + 1)..].Trim();
            }
        }

        return value;
    }
}
