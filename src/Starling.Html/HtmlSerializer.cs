using System.Buffers;
using System.Text;
using Starling.Dom;
using Starling.Html.TreeBuilder;

namespace Starling.Html;

/// <summary>
/// Serializes DOM children in tree order (HTML §13.3). The explicit
/// stack keeps deep subtrees off the call stack.
/// </summary>
public static class HtmlSerializer
{
    private static readonly SearchValues<char> TextEscapes = SearchValues.Create("&<>\u00a0");
    private static readonly SearchValues<char> AttributeEscapes = SearchValues.Create("&<>\u00a0\"");
    private static readonly SearchValues<char> XmlTextEscapes = SearchValues.Create("&<>");
    private static readonly SearchValues<char> XmlAttributeEscapes = SearchValues.Create("&<>\"\t\n\r");

    private enum TextMode
    {
        Normal = 1,
        Void,
        Raw,
        NoScript,
    }

    /// <summary>Serialize the children of <paramref name="node"/> (the
    /// <c>innerHTML</c> shape — the node's own tag is not emitted).</summary>
    public static string SerializeChildren(Node node) => SerializeChildren(node, ShadowRootSelection.None);

    /// <summary>HTML §13.3 "HTML fragment serialization algorithm" with the
    /// shadow roots that <paramref name="shadowRoots"/> selects
    /// (<c>getHTML()</c>).</summary>
    public static string SerializeChildren(Node node, ShadowRootSelection shadowRoots)
    {
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(shadowRoots);

        // Step 1: a node that serializes as void has no markup.
        var mode = Mode(node as Element);
        if (mode == TextMode.Void)
        {
            return "";
        }

        var sb = new StringBuilder();
        var work = new Stack<Work>();
        PushChildren(node, shadowRoots, work, mode == TextMode.Raw);
        Drain(work, shadowRoots, omitPasswordValues: false, sb);
        return sb.ToString();
    }

    // §13.3 step 3: a template element stands for its template contents.
    private static Node ChildSource(Node node) => node is HtmlTemplateElement template ? template.Content : node;

    /// <summary>Serialize <paramref name="node"/> itself and its subtree (the
    /// <c>outerHTML</c> shape).</summary>
    public static string SerializeNode(Node node) => SerializeNode(node, omitPasswordValues: false);

    /// <summary>The <c>outerHTML</c> shape of <paramref name="node"/>, without the <c>value</c> attribute of any
    /// password field in the subtree. Not the spec's serialization: it is for readers outside the page.</summary>
    public static string SerializeNodeWithoutPasswordValues(Node node) => SerializeNode(node, omitPasswordValues: true);

    private static string SerializeNode(Node node, bool omitPasswordValues)
    {
        ArgumentNullException.ThrowIfNull(node);
        var sb = new StringBuilder();
        var work = new Stack<Work>();
        work.Push(new Work(node, node is Text && Mode(node.ParentNode as Element) == TextMode.Raw, null));
        Drain(work, ShadowRootSelection.None, omitPasswordValues, sb);
        return sb.ToString();
    }

    // One step of the walk: a node to serialize, or markup to append once the
    // node's children are done.
    private readonly record struct Work(Node? Node, bool Raw, string? Markup);

    private static void Drain(Stack<Work> work, ShadowRootSelection shadowRoots, bool omitPasswordValues, StringBuilder sb)
    {
        while (work.TryPop(out var item))
        {
            if (item.Markup is { } markup)
            {
                sb.Append(markup);
                continue;
            }

            switch (item.Node)
            {
                case Element element:
                    SerializeElement(element, shadowRoots, omitPasswordValues, work, sb);
                    break;
                case Text text:
                    if (item.Raw)
                    {
                        sb.Append(text.Data);
                    }
                    else
                    {
                        AppendEscaped(text.Data, sb, attribute: false);
                    }
                    break;
                case Comment comment:
                    sb.Append("<!--").Append(comment.Data).Append("-->");
                    break;
                case ProcessingInstruction pi:
                    sb.Append("<?").Append(pi.Target).Append(' ').Append(pi.Data).Append("?>");
                    break;
                case DocumentType doctype:
                    sb.Append("<!DOCTYPE ").Append(doctype.Name).Append('>');
                    break;
                case { } other:
                    // Document / DocumentFragment: serialize the children only.
                    PushChildren(other, shadowRoots, work);
                    break;
            }
        }
    }

    // Pushes the markup of node's children so that it pops in tree order: a
    // selected shadow root first (§13.3 step 4), then the children (step 5).
    private static void PushChildren(Node node, ShadowRootSelection shadowRoots, Stack<Work> work, bool raw = false)
    {
        var source = ChildSource(node);
        for (var child = source.LastChild; child is not null; child = child.PreviousSibling)
        {
            work.Push(new Work(child, raw, null));
        }

        if (node is Element { ShadowRoot: { } shadow } && shadowRoots.Includes(shadow))
        {
            work.Push(new Work(null, false, "</template>"));
            for (var child = shadow.LastChild; child is not null; child = child.PreviousSibling)
            {
                work.Push(new Work(child, false, null));
            }

            work.Push(new Work(null, false, DeclarativeShadowRootStartTag(shadow)));
        }
    }

    private static string DeclarativeShadowRootStartTag(ShadowRoot shadow)
    {
        var sb = new StringBuilder("<template shadowrootmode=\"");
        sb.Append(shadow.Mode == ShadowRootMode.Open ? "open" : "closed").Append('"');
        if (shadow.DelegatesFocus)
        {
            sb.Append(" shadowrootdelegatesfocus=\"\"");
        }

        if (shadow.Serializable)
        {
            sb.Append(" shadowrootserializable=\"\"");
        }

        if (shadow.SlotAssignment == SlotAssignmentMode.Manual)
        {
            sb.Append(" shadowrootslotassignment=\"manual\"");
        }

        if (shadow.Clonable)
        {
            sb.Append(" shadowrootclonable=\"\"");
        }

        var registry = CustomElementRegistries.Of(shadow);
        if (registry is { IsScoped: true } || registry != shadow.OwnerDocument?.CustomElementHost)
        {
            sb.Append(" shadowrootcustomelementregistry=\"\"");
        }

        return sb.Append('>').ToString();
    }

    // HTML and XML both record a boundary that can reparse as null.
    // A return to the global registry has no corresponding marker.
    internal static bool NeedsRegistryAttribute(Element element)
    {
        if (element.Namespace != Element.HtmlNamespace || CustomElementRegistries.Of(element) is { IsScoped: false })
        {
            return false;
        }

        var inherited = element.ParentNode is Element or ShadowRoot
            ? CustomElementRegistries.Of(element.ParentNode) : element.OwnerDocument?.CustomElementHost;
        return CustomElementRegistries.Of(element) != inherited && !element.HasAttributeNS(null, "customelementregistry");
    }

    private static void SerializeElement(
        Element element,
        ShadowRootSelection shadowRoots,
        bool omitPasswordValues,
        Stack<Work> work,
        StringBuilder sb)
    {
        var tag = element.Namespace is Element.HtmlNamespace or HtmlTreeBuilder.SvgNs or HtmlTreeBuilder.MathMlNs
            ? element.LocalName : element.TagName;
        sb.Append('<').Append(tag);
        if (element.IsValue is { } isValue && !element.HasAttributeNS(null, "is"))
        {
            sb.Append(" is=\"");
            AppendEscaped(isValue, sb, attribute: true);
            sb.Append('"');
        }

        if (NeedsRegistryAttribute(element))
        {
            sb.Append(" customelementregistry=\"\"");
        }

        var omitValue = omitPasswordValues && HtmlFormControls.IsPasswordField(element);
        foreach (var attr in element.Attributes)
        {
            if (omitValue && attr is { Name: "value", Namespace: null })
            {
                continue;
            }

            sb.Append(' ');
            switch (attr.Namespace)
            {
                case null:
                    sb.Append(attr.LocalName);
                    break;
                case HtmlTreeBuilder.XmlNs:
                    sb.Append("xml:").Append(attr.LocalName);
                    break;
                case HtmlTreeBuilder.XmlNsNs:
                    if (attr.LocalName != "xmlns")
                    {
                        sb.Append("xmlns:");
                    }
                    sb.Append(attr.LocalName);
                    break;
                case HtmlTreeBuilder.XLinkNs:
                    sb.Append("xlink:").Append(attr.LocalName);
                    break;
                default:
                    sb.Append(attr.Name);
                    break;
            }
            sb.Append("=\"");
            AppendEscaped(attr.Value, sb, attribute: true);
            sb.Append('"');
        }
        sb.Append('>');

        var mode = Mode(element);
        if (mode != TextMode.Void)
        {
            work.Push(new Work(null, false, "</" + tag + ">"));
            PushChildren(element, shadowRoots, work, mode == TextMode.Raw);
        }
    }

    private static TextMode Mode(Element? element)
    {
        if (element is not { Namespace: Element.HtmlNamespace })
        {
            return TextMode.Normal;
        }
        var name = element.LocalName;
#if STARLING_BLOOD_ENGINE
        var mode = (TextMode)Starling.Codecs.BloodNative.HtmlTextKind(name);
        if (mode != 0)
        {
            return ForScripting(mode, element);
        }
#endif
        return ForScripting(ManagedMode(name), element);

        static TextMode ForScripting(TextMode mode, Element parent) => mode != TextMode.NoScript ? mode
            : DynamicMarkupInsertion.ScriptingEnabledFor(parent.OwnerDocument) ? TextMode.Raw : TextMode.Normal;

        static TextMode ManagedMode(string name) => name switch
        {
            "area" or "base" or "br" or "col" or "embed" or "hr" or "img" or "input" or "link" or "meta"
                or "source" or "track" or "wbr" or "basefont" or "bgsound" or "frame" or "keygen" or "param" => TextMode.Void,
            "style" or "script" or "xmp" or "iframe" or "noembed" or "noframes" or "plaintext" => TextMode.Raw,
            "noscript" => TextMode.NoScript,
            _ => TextMode.Normal,
        };
    }

    internal static void AppendEscaped(ReadOnlySpan<char> data, StringBuilder sb, bool attribute, bool xml = false)
    {
        var escapes = xml ? (attribute ? XmlAttributeEscapes : XmlTextEscapes)
            : (attribute ? AttributeEscapes : TextEscapes);
        var first = data.IndexOfAny(escapes);
        if (first < 0)
        {
            sb.Append(data);
            return;
        }
        sb.Append(data[..first]);
        data = data[first..];
#if STARLING_BLOOD_ENGINE
        // The longest replacement has six UTF-16 units. A bounded buffer
        // avoids allocating a second string for large text nodes.
        const int chunkSize = 128;
        Span<char> escaped = stackalloc char[6 * chunkSize];
        while (!data.IsEmpty)
        {
            var chunk = data[..Math.Min(data.Length, chunkSize)];
            if (Starling.Codecs.BloodNative.HtmlEscape(chunk, escaped, attribute, xml) is not { } count)
            {
                break;
            }
            sb.Append(escaped[..count]);
            data = data[chunk.Length..];
        }
#endif
        foreach (var ch in data)
        {
            switch (ch)
            {
                case '&': sb.Append("&amp;"); break;
                case '<': sb.Append("&lt;"); break;
                case '>': sb.Append("&gt;"); break;
                case '\u00a0' when !xml: sb.Append("&nbsp;"); break;
                case '"' when attribute: sb.Append("&quot;"); break;
                case '\t' when xml && attribute: sb.Append("&#9;"); break;
                case '\n' when xml && attribute: sb.Append("&#xA;"); break;
                case '\r' when xml && attribute: sb.Append("&#xD;"); break;
                default: sb.Append(ch); break;
            }
        }
    }
}

/// <summary>The shadow roots that HTML §13.3 serializes: with
/// <see cref="SerializableShadowRoots"/>, every serializable one, and always
/// those in <see cref="ShadowRoots"/>.</summary>
public sealed record ShadowRootSelection(bool SerializableShadowRoots, IReadOnlySet<ShadowRoot> ShadowRoots)
{
    /// <summary>No shadow roots, as <c>innerHTML</c> serializes.</summary>
    public static ShadowRootSelection None { get; } = new(false, new HashSet<ShadowRoot>());

    public bool Includes(ShadowRoot shadow) => (SerializableShadowRoots && shadow.Serializable) || ShadowRoots.Contains(shadow);
}
