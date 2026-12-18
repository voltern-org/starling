// SPDX-License-Identifier: Apache-2.0
using System.Collections.Frozen;

namespace Starling.Html.Sanitization;

/// <summary>The sanitization constants of HTML §8.6.5.</summary>
public static class SanitizerBuiltIns
{
    private const string Html = "http://www.w3.org/1999/xhtml";
    private const string MathMl = "http://www.w3.org/1998/Math/MathML";
    private const string Svg = "http://www.w3.org/2000/svg";
    private const string XLink = "http://www.w3.org/1999/xlink";

    /// <summary>The <c>removeElements</c> list of the built-in safe baseline
    /// configuration: the HTML elements in the Unsafe category, the obsolete
    /// <c>frame</c> element, and SVG <c>script</c> and <c>use</c>.</summary>
    public static IReadOnlyList<SanitizerName> BaselineRemoveElements { get; } =
    [
        new("base", Html), new("embed", Html), new("iframe", Html), new("object", Html), new("script", Html),
        new("frame", Html), new("script", Svg), new("use", Svg),
    ];

    private static readonly FrozenSet<SanitizerName> NonReplaceable =
        FrozenSet.ToFrozenSet<SanitizerName>([new("html", Html), new("svg", Svg), new("math", MathMl)]);

    private static readonly FrozenSet<(SanitizerName Element, SanitizerName Attribute)> NavigatingUrlAttributes =
        FrozenSet.ToFrozenSet<(SanitizerName, SanitizerName)>(
        [
            (new("a", Html), new("href", null)), (new("area", Html), new("href", null)),
            (new("form", Html), new("action", null)), (new("input", Html), new("formaction", null)),
            (new("button", Html), new("formaction", null)),
            (new("a", Svg), new("href", null)), (new("a", Svg), new("href", XLink)),
        ]);

    private static readonly FrozenSet<SanitizerName> AnimatingElements =
        FrozenSet.ToFrozenSet<SanitizerName>([new("animate", Svg), new("animateTransform", Svg), new("set", Svg)]);

    // Each entry is an element name, then its local attribute allow-list.
    private static readonly string[] DefaultHtmlElements =
    [
        "html", "head", "title", "body", "article", "section", "nav", "aside", "h1", "h2", "h3", "h4", "h5", "h6",
        "hgroup", "header", "footer", "address", "p", "hr", "pre", "blockquote:cite", "ol:reversed,start,type", "ul",
        "menu", "li:value", "dl", "dt", "dd", "figure", "figcaption", "main", "search", "div", "a:href,hreflang,type",
        "em", "strong", "small", "s", "cite", "q", "dfn", "abbr", "ruby", "rt", "rp", "data:value", "time:datetime",
        "code", "var", "samp", "kbd", "sub", "sup", "i", "b", "u", "mark", "bdi", "bdo", "span", "br", "wbr",
        "ins:cite,datetime", "del:cite,datetime", "table", "caption", "colgroup:span", "col:span", "tbody", "thead",
        "tfoot", "tr", "td:colspan,headers,rowspan", "th:abbr,colspan,headers,rowspan,scope",
    ];

    private static readonly string[] DefaultMathMlElements =
    [
        "a:href,hreflang,type", "math", "merror", "mfrac", "mi", "mmultiscripts", "mn",
        "mo:fence,form,largeop,lspace,maxsize,minsize,movablelimits,rspace,separator,stretchy,symmetric",
        "mover:accent", "mpadded:depth,height,lspace,voffset,width", "mphantom", "mprescripts", "mroot", "mrow", "ms",
        "mspace:depth,height,width", "msqrt", "mstyle", "msub", "msubsup", "msup", "mtable", "mtd:columnspan,rowspan",
        "mtext", "mtr", "munder:accentunder", "munderover:accent,accentunder", "semantics",
    ];

    private static readonly string[] DefaultSvgElements =
    [
        "a:href,hreflang,type", "circle:cx,cy,pathLength,r", "defs", "desc", "ellipse:cx,cy,pathLength,rx,ry",
        "foreignObject:height,width,x,y", "g", "line:pathLength,x1,x2,y1,y2",
        "marker:markerHeight,markerUnits,markerWidth,orient,preserveAspectRatio,refX,refY,viewBox", "metadata",
        "path:d,pathLength", "polygon:pathLength,points", "polyline:pathLength,points",
        "rect:height,pathLength,rx,ry,width,x,y", "svg:height,preserveAspectRatio,viewBox,width,x,y",
        "text:dx,dy,lengthAdjust,rotate,textLength,x,y",
        "textPath:lengthAdjust,method,path,side,spacing,startOffset,textLength", "title",
        "tspan:dx,dy,lengthAdjust,rotate,textLength,x,y",
    ];

    private static readonly string[] DefaultAttributes =
    [
        "dir", "lang", "title", "alignment-baseline", "baseline-shift", "clip-path", "clip-rule", "color",
        "color-interpolation", "cursor", "direction", "display", "displaystyle", "dominant-baseline", "fill",
        "fill-opacity", "fill-rule", "font-family", "font-size", "font-size-adjust", "font-stretch", "font-style",
        "font-variant", "font-weight", "letter-spacing", "marker-end", "marker-mid", "marker-start", "mathbackground",
        "mathcolor", "mathsize", "opacity", "paint-order", "pointer-events", "scriptlevel", "shape-rendering",
        "stop-color", "stop-opacity", "stroke", "stroke-dasharray", "stroke-dashoffset", "stroke-linecap",
        "stroke-linejoin", "stroke-miterlimit", "stroke-opacity", "stroke-width", "text-anchor", "text-decoration",
        "text-overflow", "text-rendering", "transform", "transform-origin", "unicode-bidi", "vector-effect",
        "visibility", "white-space", "word-spacing", "writing-mode",
    ];

    /// <summary>A new copy of the built-in safe default configuration.</summary>
    public static SanitizerConfig DefaultConfiguration()
    {
        var elements = new List<SanitizerElementRule>();
        AddRules(elements, DefaultHtmlElements, Html);
        AddRules(elements, DefaultMathMlElements, MathMl);
        AddRules(elements, DefaultSvgElements, Svg);
        return new SanitizerConfig
        {
            Elements = elements,
            ProcessingInstructions = [],
            Attributes = [.. DefaultAttributes.Select(static name => new SanitizerName(name, null))],
            Comments = false,
            DataAttributes = false,
            JavascriptUrls = false,
        };
    }

    private static void AddRules(List<SanitizerElementRule> rules, string[] entries, string elementNamespace)
    {
        foreach (var entry in entries)
        {
            var separator = entry.IndexOf(':', StringComparison.Ordinal);
            var name = separator < 0 ? entry : entry[..separator];
            var attributes = separator < 0 ? [] : entry[(separator + 1)..].Split(',');
            rules.Add(new SanitizerElementRule(new SanitizerName(name, elementNamespace))
            {
                Attributes = [.. attributes.Select(static attribute => new SanitizerName(attribute, null))],
            });
        }
    }

    internal static bool IsNonReplaceable(SanitizerName element) => NonReplaceable.Contains(element);

    internal static bool IsNavigatingUrlAttribute(SanitizerName element, SanitizerName attribute) =>
        NavigatingUrlAttributes.Contains((element, attribute));

    internal static bool IsAnimatingUrlAttribute(SanitizerName element, SanitizerName attribute) =>
        attribute is { Name: "attributeName", Namespace: null } && AnimatingElements.Contains(element);
}
