using System.Runtime.CompilerServices;
using Starling.Dom;
using Starling.Dom.Events;
using Starling.Js.Runtime;

namespace Starling.Bindings;

// AttrNode wrapping is handled through the Node cache since AttrNode extends Node.

/// <summary>
/// Each host node gets one JS wrapper per agent. Same-origin frames
/// share its identity, including after adoption. The wrapper's
/// prototype chain is wired so JS methods on Element/Document/Node/EventTarget
/// resolve via ordinary prototype walk.
/// </summary>
/// <remarks>
/// <para>Wrappers are stored in <see cref="ConditionalWeakTable{TKey, TValue}"/>
/// so they are released when the host node becomes unreachable. The cache is
/// keyed by the host node, not by the wrapper, so a single node observed
/// through two paths still resolves to the same JS object — preserving the
/// invariant <c>document.body === document.body</c>.</para>
/// </remarks>
public static class DomWrappers
{
    private static readonly ConditionalWeakTable<JsAgent, ConditionalWeakTable<Node, JsObject>> NodeCaches = new();

    /// <summary>Return the JS wrapper for <paramref name="target"/> on the
    /// supplied realm. Allocates a new wrapper the first time a node is
    /// observed; returns the cached wrapper on subsequent calls. The target of
    /// the Window maps to the global object. Other non-Node EventTargets fall
    /// back to a transient plain JS object.</summary>
    public static JsObject Wrap(JsRealm realm, EventTarget target)
    {
        ArgumentNullException.ThrowIfNull(realm);
        ArgumentNullException.ThrowIfNull(target);
        if (target is Node node)
        {
            return WrapNode(realm, node);
        }
        // The target of the Window is the global object.
        if (ReferenceEquals(EventTargetBinding.ResolveHost(JsValue.Object(realm.GlobalObject)), target))
        {
            return realm.GlobalObject;
        }

        if (EventTargetBinding.BoundWrapper(target) is { } bound)
        {
            return bound;
        }

        // Fallback: return a fresh wrapper bound to the host.
        var proto = realm.EventTargetPrototype ?? realm.ObjectPrototype;
        var fresh = new JsObject(proto);
        EventTargetBinding.BindWrapper(fresh, target);
        return fresh;
    }

    private static JsObject WrapNode(JsRealm realm, Node node)
    {
        var cache = NodeCaches.GetValue(realm.Agent, static _ => new());
        if (cache.TryGetValue(node, out var existing))
        {
            return existing;
        }

        // The first observer of a node can live in another window. Obtain
        // its prototype from its document without creating a frame runtime.
        if ((node as Document ?? node.OwnerDocument) is { } document
            && WindowBinding.ActiveRealm(document.OutsideTemplates()) is { } owner
            && ReferenceEquals(owner.Agent, realm.Agent))
        {
            realm = owner;
        }

        // CharacterData subtypes (Text, Comment, CData, PI) get their own
        // prototype so `instanceof Text` / `instanceof Comment` work.
        var proto = node switch
        {
            Document { IsHtml: false } => realm.XmlDocumentPrototype ?? realm.DocumentPrototype ?? realm.ObjectPrototype,
            Document => realm.HtmlDocumentPrototype ?? realm.DocumentPrototype ?? realm.ObjectPrototype,
            Element el => SelectElementPrototype(realm, el),
            AttrNode => realm.AttrPrototype ?? realm.NodePrototype ?? realm.ObjectPrototype,
            CData => NodeBindings.CDataSectionPrototypeFor(realm) ?? realm.TextPrototype ?? realm.NodePrototype ?? realm.ObjectPrototype,
            Text => realm.TextPrototype ?? realm.CharacterDataPrototype ?? realm.NodePrototype ?? realm.ObjectPrototype,
            Comment => realm.CommentPrototype ?? realm.CharacterDataPrototype ?? realm.NodePrototype ?? realm.ObjectPrototype,
            ProcessingInstruction => realm.ProcessingInstructionPrototype ?? realm.CharacterDataPrototype ?? realm.NodePrototype ?? realm.ObjectPrototype,
            ShadowRoot => realm.ShadowRootPrototype ?? realm.DocumentFragmentPrototype ?? realm.NodePrototype ?? realm.ObjectPrototype,
            DocumentFragment => realm.DocumentFragmentPrototype ?? realm.NodePrototype ?? realm.ObjectPrototype,
            DocumentType => realm.DocumentTypePrototype ?? realm.NodePrototype ?? realm.ObjectPrototype,
            _ => realm.NodePrototype ?? realm.ObjectPrototype,
        };
        JsObject wrapper = node switch
        {
            Document doc => new JsDocumentWrapper(proto, doc, realm),
            Element { LocalName: "form" or "select", Namespace: Element.HtmlNamespace } element => new JsFormElementWrapper(proto, element, realm),
            _ => new JsObject(proto),
        };
        EventTargetBinding.BindWrapper(wrapper, node);
        IdlInterfaces.ApplyUnforgeable(realm, node, wrapper);
        cache.Add(node, wrapper);
        return wrapper;
    }

    // Pick the element's real per-interface prototype so instanceof and
    // Object.getPrototypeOf hold structurally. HTML elements resolve through the
    // realm's tag→interface map (falling back to HTMLUnknownElement). An SVG
    // element takes the interface bound to its C# type, or SVGElement for an
    // unknown local name. MathML elements use MathMLElement; other namespaces
    // keep Element.prototype.
    private static JsObject SelectElementPrototype(JsRealm realm, Element element)
    {
        if (element.Namespace == Element.HtmlNamespace)
        {
            if (realm.HtmlInterfacePrototypesByTag is { } map
                && map.TryGetValue(element.LocalName, out var proto))
            {
                return proto;
            }

            // A valid custom element name has the HTMLElement interface until
            // it is upgraded; a failed creation is an HTMLUnknownElement.
            if (CustomElementNames.IsValid(element.LocalName)
                && element.CustomElementState is not (CustomElementState.Uncustomized or CustomElementState.Failed)
                && realm.HtmlElementPrototype is { } htmlElementPrototype)
            {
                return htmlElementPrototype;
            }

            return realm.HtmlUnknownElementPrototype
                ?? realm.HtmlElementPrototype
                ?? realm.ElementPrototype
                ?? realm.ObjectPrototype;
        }

        if (element is Dom.Svg.SvgElement
            && IdlInterfaces.PrototypeBelow(realm, element.GetType(), typeof(Dom.Svg.SvgElement)) is { } svgPrototype)
        {
            return svgPrototype;
        }

        if (NodeBindings.ElementPrototypesByNamespace.TryGetValue(realm, out var byNamespace)
            && byNamespace.TryGetValue(element.Namespace, out var namespaceProto))
        {
            return namespaceProto;
        }

        return realm.ElementPrototype ?? realm.ObjectPrototype;
    }

    /// <summary>Wrap an <see cref="AttrNode"/> in a JS object bound to the
    /// Attr prototype. Uses the same node cache so identity is stable.</summary>
    public static JsObject WrapAttr(JsRealm realm, AttrNode attr) => WrapNode(realm, attr);

    /// <summary>Resolve the host <see cref="AttrNode"/> from a JS wrapper, or null.</summary>
    public static AttrNode? UnwrapAttr(JsValue v) => UnwrapNode(v) as AttrNode;

    /// <summary>Wrap a node with an explicit prototype (used by constructors that
    /// create detached nodes where the default prototype-selection heuristic would
    /// pick the wrong type — e.g. <c>new Text("…")</c> creates a Text with
    /// TextPrototype, not the generic NodePrototype).</summary>
    public static JsObject WrapWithProto(JsRealm realm, Node node, JsObject proto)
    {
        ArgumentNullException.ThrowIfNull(realm);
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(proto);
        var cache = NodeCaches.GetValue(realm.Agent, static _ => new());
        if (cache.TryGetValue(node, out var existing))
        {
            return existing;
        }

        var wrapper = new JsObject(proto);
        EventTargetBinding.BindWrapper(wrapper, node);
        IdlInterfaces.ApplyUnforgeable(realm, node, wrapper);
        cache.Add(node, wrapper);
        return wrapper;
    }

    /// <summary>Resolve the host <see cref="Node"/> backing a JS wrapper, or
    /// null when the object is not a wrapped DOM node.</summary>
    public static Node? UnwrapNode(JsValue v) =>
        EventTargetBinding.ResolveHost(v) as Node;

    public static Element? UnwrapElement(JsValue v) => UnwrapNode(v) as Element;
    public static Document? UnwrapDocument(JsValue v) => UnwrapNode(v) as Document;

    /// <summary>Convenience for proto methods: returns null when <c>this</c> is
    /// not a wrapped node of the expected type.</summary>
    internal static T? UnwrapAs<T>(JsValue v) where T : class => EventTargetBinding.ResolveHost(v) as T;

    /// <summary>Build a plain JS object representing an <see cref="Attr"/> value.
    /// Attr is not a Node in DOM4+, so we create a simple bag with the relevant
    /// properties (name, localName, value, namespaceURI, prefix, ownerElement,
    /// specified) — sufficient for the WPT attribute accessor tests.</summary>
    public static JsObject WrapAttr(JsRealm realm, Attr attr, Element? ownerElement = null)
    {
        var o = new JsObject(realm.ObjectPrototype);
        // Compute localName and prefix from the qualified name (e.g. "xml:lang" → prefix="xml", localName="lang")
        var name = attr.Name;
        string? prefix = null;
        string localName = name;
        var colon = name.IndexOf(':');
        if (colon > 0) { prefix = name[..colon]; localName = name[(colon + 1)..]; }
        o.Set("name", JsValue.String(name));
        o.Set("localName", JsValue.String(localName));
        o.Set("value", JsValue.String(attr.Value ?? ""));
        o.Set("namespaceURI", attr.Namespace is null ? JsValue.Null : JsValue.String(attr.Namespace));
        o.Set("prefix", prefix is null ? JsValue.Null : JsValue.String(prefix));
        o.Set("specified", JsValue.True);
        if (ownerElement is not null)
        {
            o.Set("ownerElement", JsValue.Object(DomWrappers.Wrap(realm, ownerElement)));
        }
        else
        {
            o.Set("ownerElement", JsValue.Null);
        }

        return o;
    }
}

/// <summary>
/// Exotic JS object backing a <c>Document</c> wrapper: a legacy platform object
/// with named properties (HTML §3.1.5). <c>document[name]</c> / <c>name in
/// document</c> resolve to the named <c>embed</c>/<c>form</c>/<c>iframe</c>/
/// <c>img</c>/<c>object</c> element(s) — a single iframe yields its content
/// window, a single other element yields the element, several yield an
/// HTMLCollection — but only when the name is not already an own/prototype
/// property (so document methods and attributes still win).
/// </summary>
internal sealed class JsDocumentWrapper : JsObject
{
    private readonly Document _doc;
    private readonly JsRealm _realm;

    public JsDocumentWrapper(JsObject proto, Document doc, JsRealm realm) : base(proto)
    {
        _doc = doc;
        doc.SerializeInputColor = Html.HtmlColorWell.Serialize;
        SlotChangeSignals.AttachIfMissing(doc, MutationObservationBindings.NotificationsFor(realm));
        _realm = realm;

        // A named element never hides an expando or a prototype property.
        ExposeOnlyUnshadowedNames();
    }

    private static bool NameAccessible(Element e) =>
        e.Namespace == Element.HtmlNamespace
        && (e.LocalName is "form" or "iframe" or "img" || (e.LocalName is "embed" or "object" && IsExposed(e)))
        && !string.IsNullOrEmpty(e.GetAttributeNS(null, "name"));

    // id grants a named property for exposed object elements, and for img
    // elements that also carry a name attribute.
    private static bool IdAccessible(Element e) =>
        e.Namespace == Element.HtmlNamespace
        && !string.IsNullOrEmpty(e.GetAttributeNS(null, "id"))
        && ((e.LocalName == "object" && IsExposed(e))
            || (e.LocalName == "img" && !string.IsNullOrEmpty(e.GetAttributeNS(null, "name"))));

    // HTML §3.1.5: an exposed object ancestor hides nested object and embed names.
    private static bool IsExposed(Element e)
    {
        for (var ancestor = e.ParentNode; ancestor is not null; ancestor = ancestor.ParentNode)
        {
            if (ancestor is Element { LocalName: "object", Namespace: Element.HtmlNamespace })
            {
                return false;
            }
        }

        return true;
    }

    private static bool Matches(Element e, string name) =>
        (NameAccessible(e) && e.GetAttributeNS(null, "name") == name)
        || (IdAccessible(e) && e.GetAttributeNS(null, "id") == name);

    // A name no indexed element carries matches nothing; one indexed element
    // needs no tree walk. Several walk the tree for tree order.
    private List<Element> NamedElements(string name)
    {
        var result = new List<Element>();
        if (string.IsNullOrEmpty(name) || !_doc.MayHaveNamedElement(name))
        {
            return result;
        }

        _doc.NamedElements.CollectCandidates(name, result);
        result.RemoveAll(e => !Matches(e, name));
        if (result.Count <= 1)
        {
            return result;
        }

        result.Clear();
        foreach (var e in _doc.DescendantElements())
        {
            if (Matches(e, name))
            {
                result.Add(e);
            }
        }

        return result;
    }

    private JsValue NamedValue(string lookupName, List<Element> matches)
    {
        if (matches.Count == 1)
        {
            var el = matches[0];
            if (el.LocalName == "iframe" && el.Namespace == Element.HtmlNamespace)
            {
                return IFrameBinding.ContentWindow(_realm, el);
            }

            return JsValue.Object(DomWrappers.Wrap(_realm, el));
        }
        // Several matches → a live HTMLCollection re-evaluated on access, keyed by
        // the SAME name the property was looked up under — not a name/id guessed
        // off the first match, which could rebuild the collection for a different
        // key when an element's id and name differ.
        return NodeBindings.BuildHtmlCollection(_realm, () => NamedElements(lookupName));
    }

    private bool ShadowedByPrototype(string name)
    {
        for (var p = GetPrototypeOf(); p is not null; p = p.GetPrototypeOf())
        {
            if (p.HasOwn(name))
            {
                return true;
            }
        }

        return false;
    }

    // The VM resolves property reads and the `in` operator through
    // GetOwnPropertyDescriptor, so the named-property lookup lives here. A named
    // property is exposed only when it is not an own data property and not
    // shadowed by anything on the prototype chain (no [LegacyOverrideBuiltins]).
    public override PropertyDescriptor? GetOwnPropertyDescriptor(string name)
    {
        if (base.GetOwnPropertyDescriptor(name) is { } own)
        {
            return own;
        }

        if (!_doc.MayHaveNamedElement(name) || ShadowedByPrototype(name))
        {
            return null;
        }

        var matches = NamedElements(name);
        if (matches.Count == 0)
        {
            return null;
        }

        return PropertyDescriptor.Data(NamedValue(name, matches), writable: true, enumerable: true, configurable: true);
    }

    public override JsValue Get(string name)
    {
        // An own property (expando) wins even when its value is undefined — decide
        // ownership via HasOwn, not the returned value, so `document.foo = undefined`
        // is not later overridden by a named element called "foo".
        if (base.HasOwn(name))
        {
            return base.Get(name);
        }

        if (_doc.MayHaveNamedElement(name) && !ShadowedByPrototype(name) && NamedElements(name) is { Count: > 0 } matches)
        {
            return NamedValue(name, matches);
        }

        return base.Get(name); // prototype / built-ins (getElementById, …) resolve here
    }

    public override bool HasOwn(string name)
    {
        if (base.HasOwn(name))
        {
            return true;
        }

        return _doc.MayHaveNamedElement(name) && !ShadowedByPrototype(name) && NamedElements(name).Count > 0;
    }

    // The supported property names (HTML §3.1.5): the name of each accessible
    // embed/form/iframe/img/object and the id of each accessible object / named
    // img, in tree order, de-duplicated and not shadowed by a prototype property.
    private IEnumerable<string> SupportedNames()
    {
        // Suppress names that already exist as an own (expando) property: those win
        // (GetOwnPropertyDescriptor returns the own property first), so emitting the
        // supported name too would put a duplicate in the own-key list.
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var e in _doc.DescendantElements())
        {
            if (NameAccessible(e) && e.GetAttributeNS(null, "name") is { Length: > 0 } n
                && !base.HasOwn(n) && !ShadowedByPrototype(n) && seen.Add(n))
            {
                yield return n;
            }

            if (IdAccessible(e) && e.GetAttributeNS(null, "id") is { Length: > 0 } id
                && !base.HasOwn(id) && !ShadowedByPrototype(id) && seen.Add(id))
            {
                yield return id;
            }
        }
    }

    // Legacy platform objects enumerate supported property names BEFORE ordinary
    // own (expando) keys; Keys and OwnPropertyKeys must agree on that order.
    public override IEnumerable<string> Keys
    {
        get
        {
            foreach (var n in SupportedNames())
            {
                yield return n;
            }

            foreach (var k in base.Keys)
            {
                yield return k;
            }
        }
    }

    public override IEnumerable<Starling.Js.Runtime.JsPropertyKey> OwnPropertyKeys
    {
        get
        {
            foreach (var n in SupportedNames())
            {
                yield return Starling.Js.Runtime.JsPropertyKey.String(n);
            }

            foreach (var k in base.OwnPropertyKeys)
            {
                yield return k;
            }
        }
    }
}

