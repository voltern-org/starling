using System.Collections.Frozen;
using Starling.Dom;
using Starling.Html.Sanitization;
using Starling.Html.Tokenizer;

namespace Starling.Html.TreeBuilder;

public sealed partial class HtmlTreeBuilder
{
    private static bool IsMathMlTextIntegrationPoint(Element e)
        => e.Namespace == MathMlNs && e.LocalName is "mi" or "mo" or "mn" or "ms" or "mtext";

    private static bool IsHtmlIntegrationPoint(Element e)
    {
        if (e.Namespace == MathMlNs && e.LocalName == "annotation-xml")
        {
            var enc = e.GetAttribute("encoding");
            return enc is not null &&
                (enc.Equals("text/html", StringComparison.OrdinalIgnoreCase) ||
                 enc.Equals("application/xhtml+xml", StringComparison.OrdinalIgnoreCase));
        }
        return e.Namespace == SvgNs && e.LocalName is "foreignObject" or "desc" or "title";
    }

    // HTML start tags that break out of foreign content (§13.2.6.5).
    private static readonly FrozenSet<string> ForeignBreakout = new[]
    {
        "b", "big", "blockquote", "body", "br", "center", "code", "dd", "div", "dl",
        "dt", "em", "embed", "h1", "h2", "h3", "h4", "h5", "h6", "head", "hr", "i",
        "img", "li", "listing", "menu", "meta", "nobr", "ol", "p", "pre", "ruby", "s",
        "small", "span", "strong", "strike", "sub", "sup", "table", "tt", "u", "ul", "var",
    }.ToFrozenSet(StringComparer.Ordinal);

    private void HandleForeignContent(HtmlToken token)
    {
        switch (token)
        {
            case CharacterToken { CodePoint: 0 }:
                InsertCharacter('�');
                return;
            case CharacterToken c:
                InsertCharacter(c.CodePoint);
                if (!IsWhitespaceChar(c.CodePoint))
                {
                    _framesetOk = false;
                }

                return;
            case CommentToken comment:
                InsertComment(comment);
                return;
            case ProcessingInstructionToken instruction:
                InsertProcessingInstruction(instruction);
                return;
            case DoctypeToken:
                return;

            case StartTagToken start:
                if (AdjustedCurrentNode is not { } current)
                {
                    return;
                }
                var ns = ParserNamespace(current);
                var flags = (start.Name == "font" && HasFontBreakoutAttr(start) ? 2 : 0)
                    | (ns == SvgNs ? 4 : 0) | (start.SelfClosing ? 8 : 0);
                var action = ForeignRule(start.Name, flags);
                if (action == ForeignAction.Html)
                {
                    BreakOutOfForeignContent(start);
                    return;
                }
                InsertForeignElement(start, ns);
                if (action == ForeignAction.FinishScript)
                {
                    FinishSvgScript();
                }
                else if (start.SelfClosing)
                {
                    _openElements.Pop();
                }
                return;
            case EndTagToken end:
                var svgScript = _openElements.Current is { Namespace: SvgNs, LocalName: "script" };
                switch (ForeignRule(end.Name, svgScript ? 17 : 1))
                {
                    case ForeignAction.Html:
                        BreakOutOfForeignContent(end);
                        break;
                    case ForeignAction.FinishScript:
                        FinishSvgScript();
                        break;
                    default:
                        ForeignEndTag(end);
                        break;
                }
                return;
        }
    }

    private enum ForeignAction
    {
        Foreign = 1,
        Html,
        FinishScript,
    }

    private static ForeignAction ForeignRule(string name, int flags)
    {
#if STARLING_BLOOD_ENGINE
        if (Starling.Codecs.BloodNative.HtmlForeignToken(name, flags) is > 0 and var result)
        {
            return (ForeignAction)result;
        }
#endif
        if ((flags & 1) != 0)
        {
            if (name is "p" or "br")
            {
                return ForeignAction.Html;
            }
            return (flags & 16) != 0 && name == "script" ? ForeignAction.FinishScript : ForeignAction.Foreign;
        }
        if ((flags & 12) == 12 && name == "script")
        {
            return ForeignAction.FinishScript;
        }
        return ForeignBreakout.Contains(name) || (flags & 2) != 0 && name == "font"
            ? ForeignAction.Html : ForeignAction.Foreign;
    }

    private void BreakOutOfForeignContent(HtmlToken token)
    {
        for (var i = _openElements.Count - 1; i >= 0; i--)
        {
            var target = _openElements[i];
            if (target.Namespace != HtmlNs && !IsMathMlTextIntegrationPoint(target) && !IsHtmlIntegrationPoint(target))
            {
                continue;
            }
            if (target is HtmlTemplateElement template && ParserNamespace(template) != HtmlNs)
            {
                return;
            }
            while (_openElements.Count > i + 1)
            {
                _openElements.Pop();
            }

            // The fragment context can still be foreign. Reprocessing
            // through the dispatcher would return to the same rule.
            ProcessUsingInsertionMode(token);
            return;
        }
    }

    private void FinishSvgScript()
    {
        FlushText();
        var script = _openElements.Pop();
        ScriptTextSlot.Set(script, script.ChildText);
        if (_dynamic is not null && script.OwnerDocument == _document || _adjusted is not null)
        {
            _scriptReady = script;
        }
    }

    private static bool HasFontBreakoutAttr(StartTagToken token)
    {
        foreach (var a in token.Attributes)
        {
            if (a.Name is "color" or "face" or "size")
            {
                return true;
            }
        }

        return false;
    }

    private void ForeignEndTag(EndTagToken end)
    {
        var i = _openElements.Count - 1;
        var node = _openElements[i];
        // (parse error if names mismatch — not tracked for the tree result.)
        if (node is HtmlTemplateElement)
        {
            ForeignEndTagAtTemplate(end);
            return;
        }

        // The fragment parser's synthetic html root cannot match an end tag.
        while (i > 0)
        {
            // The token name is already lowercased by the tokenizer; compare
            // case-insensitively so a foreign element's mixed-case local name
            // (e.g. foreignObject) matches without allocating a lowercased copy.
            if (Starling.Common.Text.AsciiCase.EqualsIgnoreCase(node.LocalName, end.Name))
            {
                _openElements.PopUntilElement(node);
                return;
            }
            i--;
            node = _openElements[i];
            if (node is HtmlTemplateElement)
            {
                ForeignEndTagAtTemplate(end);
                return;
            }

            if (node.Namespace == HtmlNs)
            {
                ProcessUsingInsertionMode(end);
                return;
            }
        }
    }

    // §13.2.6.5 "any other end tag", when the walk reaches a template element.
    private void ForeignEndTagAtTemplate(EndTagToken end)
    {
        if (end.Name == "template")
        {
            HandleInHead(end);
        }
    }

    private void InsertForeignElement(StartTagToken token, string @namespace)
    {
        var localName = @namespace == SvgNs && SvgTagNames.TryGetValue(token.Name, out var adjusted)
            ? adjusted
            : token.Name;

        var element = _document.CreateElementNS(@namespace, localName);
        if (@namespace == SvgNs && localName == "script" && (_dynamic is not null
            || _adjusted is { ScriptsRunWhenInserted: false }))
        {
            // Connection must not run a parser-inserted script. Only an
            // explicit end tag or a self-closing start tag can prepare it.
            element.ScriptAlreadyStarted = true;
        }
        foreach (var attr in token.Attributes)
        {
            ApplyForeignAttribute(element, @namespace, attr, _adjusted?.Sanitizer);
        }

        InsertElementAtAppropriatePlace(element);
        _openElements.Push(element);
    }

    private static void ApplyForeignAttribute(Element element, string @namespace, HtmlAttribute attr, ParserSanitizer? sanitizer)
    {
        // §13.2.6.5 adjust foreign attributes: a handful map into the xlink/xml/
        // xmlns namespaces with a prefixed qualified name.
        if (ForeignAttrNamespaces.TryGetValue(attr.Name, out var mapped))
        {
            var local = mapped.qualified[(mapped.qualified.IndexOf(':') + 1)..];
            if (sanitizer?.AllowsAttribute(local, mapped.ns, attr.Value, element.LocalName, @namespace) != false)
            {
                element.SetAttributeNS(mapped.ns, mapped.qualified, attr.Value);
            }

            return;
        }

        var name = attr.Name;
        if (@namespace == MathMlNs && name == "definitionurl")
        {
            name = "definitionURL";
        }
        else if (@namespace == SvgNs && SvgAttrNames.TryGetValue(name, out var svgName))
        {
            name = svgName;
        }

        if (sanitizer?.AllowsAttribute(name, attributeNamespace: null, attr.Value, element.LocalName, @namespace) == false)
        {
            return;
        }

        if (name == attr.Name)
        {
            element.SetAttribute(name, attr.Value); // no case change needed.
        }
        else
        {
            element.SetAttributeNS(null, name, attr.Value); // preserve adjusted case.
        }
    }

    private static readonly FrozenDictionary<string, (string? ns, string qualified)> ForeignAttrNamespaces = new Dictionary<string, (string? ns, string qualified)>(StringComparer.Ordinal)
    {
        ["xlink:actuate"] = (XLinkNs, "xlink:actuate"),
        ["xlink:arcrole"] = (XLinkNs, "xlink:arcrole"),
        ["xlink:href"] = (XLinkNs, "xlink:href"),
        ["xlink:role"] = (XLinkNs, "xlink:role"),
        ["xlink:show"] = (XLinkNs, "xlink:show"),
        ["xlink:title"] = (XLinkNs, "xlink:title"),
        ["xlink:type"] = (XLinkNs, "xlink:type"),
        ["xml:lang"] = (XmlNs, "xml:lang"),
        ["xml:space"] = (XmlNs, "xml:space"),
        ["xmlns"] = (XmlNsNs, "xmlns"),
        ["xmlns:xlink"] = (XmlNsNs, "xmlns:xlink"),
    }.ToFrozenDictionary(StringComparer.Ordinal);

    private static readonly FrozenDictionary<string, string> SvgTagNames = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["altglyph"] = "altGlyph",
        ["altglyphdef"] = "altGlyphDef",
        ["altglyphitem"] = "altGlyphItem",
        ["animatecolor"] = "animateColor",
        ["animatemotion"] = "animateMotion",
        ["animatetransform"] = "animateTransform",
        ["clippath"] = "clipPath",
        ["feblend"] = "feBlend",
        ["fecolormatrix"] = "feColorMatrix",
        ["fecomponenttransfer"] = "feComponentTransfer",
        ["fecomposite"] = "feComposite",
        ["feconvolvematrix"] = "feConvolveMatrix",
        ["fediffuselighting"] = "feDiffuseLighting",
        ["fedisplacementmap"] = "feDisplacementMap",
        ["fedistantlight"] = "feDistantLight",
        ["fedropshadow"] = "feDropShadow",
        ["feflood"] = "feFlood",
        ["fefunca"] = "feFuncA",
        ["fefuncb"] = "feFuncB",
        ["fefuncg"] = "feFuncG",
        ["fefuncr"] = "feFuncR",
        ["fegaussianblur"] = "feGaussianBlur",
        ["feimage"] = "feImage",
        ["femerge"] = "feMerge",
        ["femergenode"] = "feMergeNode",
        ["femorphology"] = "feMorphology",
        ["feoffset"] = "feOffset",
        ["fepointlight"] = "fePointLight",
        ["fespecularlighting"] = "feSpecularLighting",
        ["fespotlight"] = "feSpotLight",
        ["fetile"] = "feTile",
        ["feturbulence"] = "feTurbulence",
        ["foreignobject"] = "foreignObject",
        ["glyphref"] = "glyphRef",
        ["lineargradient"] = "linearGradient",
        ["radialgradient"] = "radialGradient",
        ["textpath"] = "textPath",
    }.ToFrozenDictionary(StringComparer.Ordinal);

    private static readonly FrozenDictionary<string, string> SvgAttrNames = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["attributename"] = "attributeName",
        ["attributetype"] = "attributeType",
        ["basefrequency"] = "baseFrequency",
        ["baseprofile"] = "baseProfile",
        ["calcmode"] = "calcMode",
        ["clippathunits"] = "clipPathUnits",
        ["diffuseconstant"] = "diffuseConstant",
        ["edgemode"] = "edgeMode",
        ["filterunits"] = "filterUnits",
        ["glyphref"] = "glyphRef",
        ["gradienttransform"] = "gradientTransform",
        ["gradientunits"] = "gradientUnits",
        ["kernelmatrix"] = "kernelMatrix",
        ["kernelunitlength"] = "kernelUnitLength",
        ["keypoints"] = "keyPoints",
        ["keysplines"] = "keySplines",
        ["keytimes"] = "keyTimes",
        ["lengthadjust"] = "lengthAdjust",
        ["limitingconeangle"] = "limitingConeAngle",
        ["markerheight"] = "markerHeight",
        ["markerunits"] = "markerUnits",
        ["markerwidth"] = "markerWidth",
        ["maskcontentunits"] = "maskContentUnits",
        ["maskunits"] = "maskUnits",
        ["numoctaves"] = "numOctaves",
        ["pathlength"] = "pathLength",
        ["patterncontentunits"] = "patternContentUnits",
        ["patterntransform"] = "patternTransform",
        ["patternunits"] = "patternUnits",
        ["pointsatx"] = "pointsAtX",
        ["pointsaty"] = "pointsAtY",
        ["pointsatz"] = "pointsAtZ",
        ["preservealpha"] = "preserveAlpha",
        ["preserveaspectratio"] = "preserveAspectRatio",
        ["primitiveunits"] = "primitiveUnits",
        ["refx"] = "refX",
        ["refy"] = "refY",
        ["repeatcount"] = "repeatCount",
        ["repeatdur"] = "repeatDur",
        ["requiredextensions"] = "requiredExtensions",
        ["requiredfeatures"] = "requiredFeatures",
        ["specularconstant"] = "specularConstant",
        ["specularexponent"] = "specularExponent",
        ["spreadmethod"] = "spreadMethod",
        ["startoffset"] = "startOffset",
        ["stddeviation"] = "stdDeviation",
        ["stitchtiles"] = "stitchTiles",
        ["surfacescale"] = "surfaceScale",
        ["systemlanguage"] = "systemLanguage",
        ["tablevalues"] = "tableValues",
        ["targetx"] = "targetX",
        ["targety"] = "targetY",
        ["textlength"] = "textLength",
        ["viewbox"] = "viewBox",
        ["viewtarget"] = "viewTarget",
        ["xchannelselector"] = "xChannelSelector",
        ["ychannelselector"] = "yChannelSelector",
        ["zoomandpan"] = "zoomAndPan",
    }.ToFrozenDictionary(StringComparer.Ordinal);
}
