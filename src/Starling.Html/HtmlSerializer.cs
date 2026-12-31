using System.Text;
using Starling.Dom;

namespace Starling.Html;

/// <summary>
/// Minimal, spec-aligned HTML fragment serializer
/// ([HTML §13.3](https://html.spec.whatwg.org/multipage/parsing.html#serialising-html-fragments)).
/// Walks a DOM subtree and produces HTML markup.
/// </summary>
/// <remarks>
/// <b>Covered:</b> void elements emit no closing tag and no children; text and
/// attribute values are escaped per the spec; raw-text elements
/// (<c>&lt;script&gt;</c>, <c>&lt;style&gt;</c>, …) emit their text verbatim;
/// comments, doctypes, and CDATA are serialized.
/// A <c>&lt;template&gt;</c> serializes its template contents, and a shadow
/// host can serialize its shadow root as a declarative shadow root template.
/// The walk keeps its own stack, so tree depth does not grow the call stack.
/// <para><b>Deferred:</b> the spec's <c>&lt;pre&gt;</c>/<c>&lt;textarea&gt;</c>
/// leading-newline rule.</para>
/// </remarks>
public static class HtmlSerializer
{
    private const char Nbsp = ' '; // U+00A0 NO-BREAK SPACE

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
        if (node is Element element && IsVoidElement(element.TagName))
        {
            return "";
        }

        var sb = new StringBuilder();
        var work = new Stack<Work>();
        PushChildren(node, shadowRoots, work);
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
        work.Push(new Work(node, node.ParentNode, null));
        Drain(work, ShadowRootSelection.None, omitPasswordValues, sb);
        return sb.ToString();
    }

    // One step of the walk: a node to serialize, or markup to append once the
    // node's children are done.
    private readonly record struct Work(Node? Node, Node? Parent, string? Markup);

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
                case CData cdata:
                    sb.Append("<![CDATA[").Append(cdata.Data).Append("]]>");
                    break;
                case Text text:
                    AppendText(text.Data, item.Parent, sb);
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
    private static void PushChildren(Node node, ShadowRootSelection shadowRoots, Stack<Work> work)
    {
        var source = ChildSource(node);
        for (var child = source.LastChild; child is not null; child = child.PreviousSibling)
        {
            work.Push(new Work(child, source, null));
        }

        if (node is Element { ShadowRoot: { } shadow } && shadowRoots.Includes(shadow))
        {
            work.Push(new Work(null, null, "</template>"));
            for (var child = shadow.LastChild; child is not null; child = child.PreviousSibling)
            {
                work.Push(new Work(child, shadow, null));
            }

            work.Push(new Work(null, null, DeclarativeShadowRootStartTag(shadow)));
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

        if (shadow.RegistryMode != CustomElementRegistryMode.Global && shadow.OwnerDocument?.CustomElementHost is not null)
        {
            sb.Append(" shadowrootcustomelementregistry=\"\"");
        }

        return sb.Append('>').ToString();
    }

    private static void SerializeElement(
        Element element,
        ShadowRootSelection shadowRoots,
        bool omitPasswordValues,
        Stack<Work> work,
        StringBuilder sb)
    {
        var tag = element.TagName;
        sb.Append('<').Append(tag);
        var omitValue = omitPasswordValues && HtmlFormControls.IsPasswordField(element);
        foreach (var attr in element.Attributes)
        {
            if (omitValue && attr is { Name: "value", Namespace: null })
            {
                continue;
            }

            sb.Append(' ').Append(attr.Name).Append("=\"");
            AppendAttributeValue(attr.Value, sb);
            sb.Append('"');
        }

        if (element.IsValue is { } isValue && !element.HasAttribute("is"))
        {
            sb.Append(" is=\"");
            AppendAttributeValue(isValue, sb);
            sb.Append('"');
        }

        if (element.Namespace == Element.HtmlNamespace && element.RegistryMode != CustomElementRegistryMode.Global
            && element.OwnerDocument?.CustomElementHost is not null
            && CustomElementRegistries.Inherited(element.ParentNode) == CustomElementRegistryMode.Global
            && !element.HasAttributeNS(null, "customelementregistry"))
        {
            sb.Append(" customelementregistry=\"\"");
        }

        sb.Append('>');

        if (IsVoidElement(tag))
        {
            return; // §13.3: void elements have no end tag and no children.
        }

        if (IsRawTextElement(tag))
        {
            // §13.3: raw-text / RCDATA element contents are emitted literally.
            for (var child = element.FirstChild; child is not null; child = child.NextSibling)
            {
                if (child is Text t)
                {
                    sb.Append(t.Data);
                }
            }

            sb.Append("</").Append(tag).Append('>');
            return;
        }

        work.Push(new Work(null, null, "</" + tag + ">"));
        PushChildren(element, shadowRoots, work);
    }

    private static void AppendText(string data, Node? parent, StringBuilder sb)
    {
        // §13.3: inside raw-text / RCDATA parents, text is not escaped.
        if (parent is Element pe && IsRawTextElement(pe.TagName))
        {
            sb.Append(data);
            return;
        }

        foreach (var ch in data)
        {
            switch (ch)
            {
                case '&': sb.Append("&amp;"); break;
                case '<': sb.Append("&lt;"); break;
                case '>': sb.Append("&gt;"); break;
                case Nbsp: sb.Append("&nbsp;"); break;
                default: sb.Append(ch); break;
            }
        }
    }

    private static void AppendAttributeValue(string value, StringBuilder sb)
    {
        foreach (var ch in value)
        {
            switch (ch)
            {
                case '&': sb.Append("&amp;"); break;
                case '"': sb.Append("&quot;"); break;
                case Nbsp: sb.Append("&nbsp;"); break;
                default: sb.Append(ch); break;
            }
        }
    }

    private static bool IsVoidElement(string tagName) => tagName.ToLowerInvariant() switch
    {
        "area" or "base" or "br" or "col" or "embed" or "hr" or "img" or "input"
            or "link" or "meta" or "param" or "source" or "track" or "wbr" => true,
        _ => false,
    };

    private static bool IsRawTextElement(string tagName) => tagName.ToLowerInvariant() switch
    {
        "style" or "script" or "xmp" or "iframe" or "noembed" or "noframes"
            or "noscript" or "plaintext" => true,
        _ => false,
    };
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
