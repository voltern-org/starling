using System.Collections.Frozen;
using System.Runtime.CompilerServices;
using Starling.Css.Cssom;
using Starling.Dom;
using Starling.Js.Hosting;
using Starling.Js.Runtime;

namespace Starling.Bindings;

/// <summary>
/// Installs the Node, Element and Document prototypes after EventTarget.
/// </summary>
public static class NodeBindings
{
    private static readonly ConditionalWeakTable<JsRealm, JsObject> CDataSectionPrototypes = new();

    // Per-realm prototypes for non-HTML element namespaces (SVGElement,
    // MathMLElement), consulted by DomWrappers when wrapping an element.
    internal static readonly ConditionalWeakTable<JsRealm, FrozenDictionary<string, JsObject>> ElementPrototypesByNamespace = new();

    internal static JsObject? CDataSectionPrototypeFor(JsRealm realm)
        => CDataSectionPrototypes.TryGetValue(realm, out var proto) ? proto : null;

    public static void Install(JsRealm realm)
    {
        ArgumentNullException.ThrowIfNull(realm);
        if (realm.NodePrototype is not null)
        {
            return; // idempotent
        }

        if (realm.EventTargetPrototype is null)
        {
            throw new InvalidOperationException("EventTargetBinding.Install must run before NodeBindings.Install");
        }

        InstallNode(realm);
        InstallAttr(realm);           // WPT-05: Attr extends Node
        InstallCharacterData(realm);  // WPT-03: CharacterData / Text / Comment / PI prototype hierarchy
        InstallElement(realm);
        InstallDocument(realm);

        TraversalBindings.Install(realm);
        XPathBindings.Install(realm);
        DomTreeBindings.Install(realm);
        DomTreeBindings.InstallPart(realm);
        HtmlAllCollectionBinding.Install(realm);
        HtmlDomBindings.Install(realm);
        PointerCaptureBindings.Install(realm);
        FormCollectionBindings.Install(realm);
        HtmlMembersBindings.Install(realm);

        // HTML §4.10.5.1.17. The pinned Web IDL predates the switch attribute.
        var input = new DeclarativeMembers(realm, "HTMLInputElement");
        if (input.Interface("HTMLInputElement"))
        {
            input.Bool("switch", "switch");
        }
    }

    // =====================================================================
    //                              Node
    // =====================================================================
    private static void InstallNode(JsRealm realm)
    {
        var nodeProto = new JsObject(realm.EventTargetPrototype);
        realm.NodePrototype = nodeProto;

        // Web IDL interface objects are constructors, so a class can extend
        // them; constructing one without a constructor operation throws.
        var nodeCtor = new JsNativeFunction(realm, "Node", 0, (_, _) =>
            throw new JsThrow(realm.NewTypeError("Illegal constructor")), isConstructor: true);
        nodeCtor.DefineOwnProperty("prototype",
            PropertyDescriptor.Data(JsValue.Object(nodeProto), writable: false, enumerable: false, configurable: false));
        nodeProto.DefineOwnProperty("constructor",
            PropertyDescriptor.Data(JsValue.Object(nodeCtor), writable: true, enumerable: false, configurable: true));
        IdlInterfaces.DefineClassString(nodeProto, "Node");

        realm.NodeConstructor = nodeCtor;
        realm.GlobalObject.DefineOwnProperty("Node",
            PropertyDescriptor.Data(JsValue.Object(nodeCtor), writable: true, enumerable: false, configurable: true));
    }

    // =====================================================================
    //                             Element
    // =====================================================================
    private static void InstallElement(JsRealm realm)
    {
        var elProto = new JsObject(realm.NodePrototype);
        realm.ElementPrototype = elProto;

        var elCtor = new JsNativeFunction(realm, "Element", 0, (_, _) =>
            throw new JsThrow(realm.NewTypeError("Illegal constructor")), isConstructor: true);
        elCtor.SetPrototypeOf(realm.NodeConstructor);
        elCtor.DefineOwnProperty("prototype",
            PropertyDescriptor.Data(JsValue.Object(elProto), writable: false, enumerable: false, configurable: false));
        elProto.DefineOwnProperty("constructor",
            PropertyDescriptor.Data(JsValue.Object(elCtor), writable: true, enumerable: false, configurable: true));
        IdlInterfaces.DefineClassString(elProto, "Element");
        realm.ElementConstructor = elCtor;
        realm.GlobalObject.DefineOwnProperty("Element",
            PropertyDescriptor.Data(JsValue.Object(elCtor), writable: true, enumerable: false, configurable: true));

        // HTMLElement.prototype — the base of every HTML element's real
        // interface chain (→ Element → Node → EventTarget → Object).
        var htmlElProto = new JsObject(elProto);
        var htmlElCtor = HtmlElementConstructor(realm, "HTMLElement");
        htmlElCtor.SetPrototypeOf(realm.ElementConstructor);
        htmlElCtor.DefineOwnProperty("prototype",
            PropertyDescriptor.Data(JsValue.Object(htmlElProto), writable: false, enumerable: false, configurable: false));
        htmlElProto.DefineOwnProperty("constructor",
            PropertyDescriptor.Data(JsValue.Object(htmlElCtor), writable: true, enumerable: false, configurable: true));
        IdlInterfaces.DefineClassString(htmlElProto, "HTMLElement");
        realm.GlobalObject.DefineOwnProperty("HTMLElement",
            PropertyDescriptor.Data(JsValue.Object(htmlElCtor), writable: true, enumerable: false, configurable: true));
        realm.HtmlElementPrototype = htmlElProto;
        realm.HtmlElementConstructor = htmlElCtor;

        // The HTML element interfaces, their parents and their tag names come from
        // Web IDL and the webref element list: Generated/DeclarativeMembers.g.cs.
        // DomWrappers.WrapNode reads the tag→prototype map.
        var protosByInterface = new Dictionary<string, JsObject>(StringComparer.Ordinal)
        {
            ["HTMLElement"] = htmlElProto,
        };
        foreach (var (interfaceName, parent) in Generated.DeclarativeMembersGenerated.HtmlInterfaces)
        {
            // The interface object inherits from the interface object of the parent.
            var parentPrototype = protosByInterface[parent];
            protosByInterface[interfaceName] = InstallElementInterface(realm, parentPrototype, interfaceName,
                parentPrototype.Get("constructor").AsObject, htmlConstructor: true);
        }

        var tagMap = new Dictionary<string, JsObject>(Generated.DeclarativeMembersGenerated.HtmlTags.Length, StringComparer.Ordinal);
        foreach (var (tag, interfaceName) in Generated.DeclarativeMembersGenerated.HtmlTags)
        {
            tagMap[tag] = protosByInterface[interfaceName];
        }

        // An HTML element with a tag that is not in the map is an HTMLUnknownElement.
        realm.HtmlUnknownElementPrototype = protosByInterface["HTMLUnknownElement"];
        InstallImageFactory(realm, protosByInterface["HTMLImageElement"]);
        InstallAudioFactory(realm, protosByInterface["HTMLAudioElement"]);

        // SVG 2 SVGElement and MathML Core MathMLElement: the base
        // interfaces of non-HTML elements. Generated/SvgBindings.g.cs adds the
        // SVGElement members and the SVG element interfaces that inherit from it.
        var svgProto = InstallElementInterface(realm, elProto, "SVGElement", elCtor, htmlConstructor: false);

        ElementPrototypesByNamespace.AddOrUpdate(realm, new Dictionary<string, JsObject>(StringComparer.Ordinal)
        {
            ["http://www.w3.org/2000/svg"] = svgProto,
            ["http://www.w3.org/1998/Math/MathML"] = InstallElementInterface(realm, elProto, "MathMLElement", elCtor, htmlConstructor: false),
        }.ToFrozenDictionary(StringComparer.Ordinal));
        realm.HtmlInterfacePrototypesByTag = tagMap.ToFrozenDictionary(StringComparer.Ordinal);
    }

    private static JsObject InstallElementInterface(
        JsRealm realm,
        JsObject parentPrototype,
        string interfaceName,
        JsObject? parentConstructor,
        bool htmlConstructor)
    {
        var proto = new JsObject(parentPrototype);
        var ctor = htmlConstructor
            ? HtmlElementConstructor(realm, interfaceName)
            : new JsNativeFunction(realm, interfaceName, 0, (_, _) =>
                throw new JsThrow(realm.NewTypeError("Illegal constructor")), isConstructor: true);
        ctor.SetPrototypeOf(parentConstructor ?? realm.HtmlElementConstructor ?? realm.ElementConstructor);
        ctor.DefineOwnProperty("prototype",
            PropertyDescriptor.Data(JsValue.Object(proto), writable: false, enumerable: false, configurable: false));
        proto.DefineOwnProperty("constructor",
            PropertyDescriptor.Data(JsValue.Object(ctor), writable: true, enumerable: false, configurable: true));
        IdlInterfaces.DefineClassString(proto, interfaceName);
        realm.GlobalObject.DefineOwnProperty(interfaceName,
            PropertyDescriptor.Data(JsValue.Object(ctor), writable: true, enumerable: false, configurable: true));
        return proto;
    }

    // HTML §4.8.3: Image is a legacy factory function of HTMLImageElement, so
    // its prototype property is HTMLImageElement.prototype.
    private static void InstallImageFactory(JsRealm realm, JsObject imagePrototype)
    {
        var image = new JsNativeFunction(realm, "Image", 0, (newTarget, args) =>
        {
            IdlInterfaces.RequireNew(realm, newTarget, "Image");
            var element = WindowBinding.AssociatedDocument(realm).CreateElement("img");
            for (var i = 0; i < 2 && i < args.Length; i++)
            {
                if (!args[i].IsUndefined)
                {
                    element.SetAttribute(i == 0 ? "width" : "height",
                        AbstractOperations.ToUint32(realm, args[i]).ToString(System.Globalization.CultureInfo.InvariantCulture));
                }
            }

            var wrapper = DomWrappers.Wrap(realm, element);
            wrapper.SetPrototypeOf(IdlInterfaces.NewTargetPrototype(realm, newTarget, "HTMLImageElement", imagePrototype));
            return JsValue.Object(wrapper);
        }, isConstructor: true);
        image.DefineOwnProperty("prototype",
            PropertyDescriptor.Data(JsValue.Object(imagePrototype), writable: false, enumerable: false, configurable: false));
        realm.GlobalObject.DefineOwnProperty("Image",
            PropertyDescriptor.Data(JsValue.Object(image), writable: true, enumerable: false, configurable: true));
    }

    // HTML §4.8.10: Audio(src) creates an audio element with preload=auto and the src, which starts its load.
    private static void InstallAudioFactory(JsRealm realm, JsObject audioPrototype)
    {
        var audio = new JsNativeFunction(realm, "Audio", 0, (newTarget, args) =>
        {
            IdlInterfaces.RequireNew(realm, newTarget, "Audio");
            var element = WindowBinding.AssociatedDocument(realm).CreateElement("audio");
            element.SetAttribute("preload", "auto");
            if (args.Length > 0 && !args[0].IsUndefined)
            {
                element.SetAttribute("src", IdlMarshal.ToDomString(realm, args[0]));
            }

            var wrapper = DomWrappers.Wrap(realm, element);
            wrapper.SetPrototypeOf(IdlInterfaces.NewTargetPrototype(realm, newTarget, "HTMLAudioElement", audioPrototype));
            return JsValue.Object(wrapper);
        }, isConstructor: true);
        audio.DefineOwnProperty("prototype",
            PropertyDescriptor.Data(JsValue.Object(audioPrototype), writable: false, enumerable: false, configurable: false));
        realm.GlobalObject.DefineOwnProperty("Audio",
            PropertyDescriptor.Data(JsValue.Object(audio), writable: true, enumerable: false, configurable: true));
    }

    // An interface object with [HTMLConstructor]: HTMLElement and the HTML
    // element interfaces, which construct custom elements.
    private static JsNativeFunction HtmlElementConstructor(JsRealm realm, string interfaceName)
    {
        JsNativeFunction? ctor = null;
        ctor = new JsNativeFunction(realm, interfaceName, 0, (thisV, _) =>
            CustomElementsBinding.ConstructHtmlElement(realm, ctor!, thisV), isConstructor: true);
        return ctor;
    }

    // =====================================================================
    //                            Document
    // =====================================================================
    private static void InstallDocument(JsRealm realm)
    {
        var docProto = new JsObject(realm.NodePrototype);
        realm.DocumentPrototype = docProto;

        TraversalBindings.InstallNodeFilter(realm);

        // DOM §4.5 — "new Document()" creates an XML document (no HTML semantics).
        // Not blocked in the spec; creating a Document via the constructor is valid.
        var docCtor = new JsNativeFunction(realm, "Document", 0, (newTarget, _) =>
        {
            var prototype = IdlInterfaces.NewTargetPrototype(realm, newTarget, "Document", docProto);
            var doc = new Document { IsHtml = false };
            var wrapper = DomWrappers.Wrap(realm, doc);
            wrapper.SetPrototypeOf(prototype);
            return JsValue.Object(wrapper);
        }, isConstructor: true);
        docCtor.SetPrototypeOf(realm.NodeConstructor!);
        docCtor.DefineOwnProperty("prototype",
            PropertyDescriptor.Data(JsValue.Object(docProto), writable: false, enumerable: false, configurable: false));
        docProto.DefineOwnProperty("constructor",
            PropertyDescriptor.Data(JsValue.Object(docCtor), writable: true, enumerable: false, configurable: true));
        IdlInterfaces.DefineClassString(docProto, "Document");
        realm.DocumentConstructor = docCtor;
        realm.GlobalObject.DefineOwnProperty("Document",
            PropertyDescriptor.Data(JsValue.Object(docCtor), writable: true, enumerable: false, configurable: true));

        // XMLDocument (DOM §4.5) — the interface of a document produced by
        // createDocument / DOMParser XML parsing. Its prototype inherits from
        // Document.prototype; a non-HTML Document wraps with it.
        var xmlDocProto = new JsObject(docProto);
        realm.XmlDocumentPrototype = xmlDocProto;
        var xmlDocCtor = new JsNativeFunction(realm, "XMLDocument", 0, (_, _) =>
            throw new JsThrow(realm.NewTypeError("Illegal constructor")), isConstructor: false);
        xmlDocCtor.SetPrototypeOf(docCtor);
        xmlDocCtor.DefineOwnProperty("prototype",
            PropertyDescriptor.Data(JsValue.Object(xmlDocProto), writable: false, enumerable: false, configurable: false));
        xmlDocProto.DefineOwnProperty("constructor",
            PropertyDescriptor.Data(JsValue.Object(xmlDocCtor), writable: true, enumerable: false, configurable: true));
        IdlInterfaces.DefineClassString(xmlDocProto, "XMLDocument");
        realm.GlobalObject.DefineOwnProperty("XMLDocument",
            PropertyDescriptor.Data(JsValue.Object(xmlDocCtor), writable: true, enumerable: false, configurable: true));
        // HTML 3.1.1 makes HTMLDocument another name for Document. Browsers instead give
        // HTML documents an HTMLDocument interface of their own that inherits from
        // Document, and pages test for its class string, so Starling follows them.
        var htmlDocProto = new JsObject(docProto);
        realm.HtmlDocumentPrototype = htmlDocProto;
        var htmlDocCtor = new JsNativeFunction(realm, "HTMLDocument", 0, (_, _) =>
            throw new JsThrow(realm.NewTypeError("Illegal constructor")), isConstructor: false);
        htmlDocCtor.SetPrototypeOf(docCtor);
        htmlDocCtor.DefineOwnProperty("prototype",
            PropertyDescriptor.Data(JsValue.Object(htmlDocProto), writable: false, enumerable: false, configurable: false));
        htmlDocProto.DefineOwnProperty("constructor",
            PropertyDescriptor.Data(JsValue.Object(htmlDocCtor), writable: true, enumerable: false, configurable: true));
        IdlInterfaces.DefineClassString(htmlDocProto, "HTMLDocument");
        realm.GlobalObject.DefineOwnProperty("HTMLDocument",
            PropertyDescriptor.Data(JsValue.Object(htmlDocCtor), writable: true, enumerable: false, configurable: true));
    }

    // ---- helpers ---------------------------------------------------------

    /// <summary>Build a real <see cref="JsArray"/> snapshot of a DOM result list.
    /// <para>Spec note: <c>Element.children</c>, <c>Element.childNodes</c>,
    /// <c>Document.getElementsByTagName</c>, and
    /// <c>Document.getElementsByClassName</c> are spec'd as <em>live</em>
    /// collections (HTMLCollection / NodeList). We simplify to a snapshot
    /// <see cref="JsArray"/>; the live-collection plumbing is a separate
    /// follow-up. <c>Document.querySelectorAll</c> is spec'd as a static
    /// NodeList, so a snapshot array is spec-correct there.</para></summary>
    internal static JsValue MakeArray(JsRealm realm, IReadOnlyList<JsValue> items)
    {
        var arr = new JsArray(realm, items);
        return JsValue.Object(arr);
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<JsRealm, JsObject> HtmlCollectionProtos = new();

    internal static JsObject HtmlCollectionPrototype(JsRealm realm)
    {
        if (HtmlCollectionProtos.TryGetValue(realm, out var proto))
        {
            return proto;
        }

        // The global HTMLCollection.prototype, so instanceof holds and derived collections inherit.
        proto = IdlInterfaces.OptionalParent(realm, "HTMLCollection") is not null
            ? IdlInterfaces.ExistingPrototype(realm, "HTMLCollection")
            : new JsObject(realm.ObjectPrototype);
        proto.DefineOwnProperty(Starling.Js.Intrinsics.SymbolCtor.ToStringTag,
            PropertyDescriptor.Data(JsValue.String("HTMLCollection"), writable: false, enumerable: false, configurable: true));
        // length is a read-only accessor on the prototype (per WebIDL it is an
        // interface attribute, NOT an own property of the instance), so
        // collection.hasOwnProperty("length") is false and it never appears in the
        // instance's own-key list.
        EventTargetBinding.DefineAccessor(realm, proto, "length",
            (thisV, _) => JsValue.Number(IdlInterfaces.Unwrap<HtmlCollection>(thisV)?.Length ?? 0));
        EventTargetBinding.DefineMethod(realm, proto, "item", (thisV, args) =>
            IdlInterfaces.Unwrap<HtmlCollection>(thisV) is { } c && args.Length > 0
                ? IdlMarshal.Wrap(realm, c.Item((int)JsValue.ToNumber(args[0]))) : JsValue.Null, length: 1);
        EventTargetBinding.DefineMethod(realm, proto, "namedItem", (thisV, args) =>
            IdlInterfaces.Unwrap<HtmlCollection>(thisV) is { } c && args.Length > 0
                ? IdlMarshal.Wrap(realm, c.NamedItem(IdlMarshal.ToDomString(realm, args[0]))) : JsValue.Null, length: 1);
        JsValue Iterate(JsValue thisV, JsValue[] _)
        {
            if (IdlInterfaces.Unwrap<HtmlCollection>(thisV) is { } c)
            {
                return Starling.Js.Intrinsics.IteratorIntrinsics.CreateArrayIterator(
                    realm, IdlMarshal.WrapNodeArray(realm, c.Items), Starling.Js.Intrinsics.ArrayIteratorKind.Value);
            }

            return JsValue.Undefined;
        }
        // HTMLCollection is iterable but, unlike NodeList, its WebIDL has no
        // value-iterator declaration — so it exposes @@iterator only, with no
        // named values/keys/entries/forEach methods (the WPT iterator test
        // checks `"values" in collection` is false).
        var iterFn = new JsNativeFunction(realm, "values", 0, Iterate, isConstructor: false);
        proto.DefineOwnProperty(Starling.Js.Intrinsics.SymbolCtor.Iterator,
            PropertyDescriptor.Data(JsValue.Object(iterFn), writable: true, enumerable: false, configurable: true));
        HtmlCollectionProtos.Add(realm, proto);
        return proto;
    }

    /// <summary>A live HTMLCollection over the elements yielded by <paramref name="source"/>.</summary>
    internal static JsValue BuildHtmlCollection(JsRealm realm, Func<IReadOnlyList<Element>> source)
        => JsValue.Object(CollectionsBindings.HTMLCollectionProperties.Wrap(realm, HtmlCollectionPrototype(realm), new(source)));

    /// <summary>A live HTMLCollection whose members depend only on the tree and attributes
    /// in the document of <paramref name="root"/>, so reads reuse a snapshot until it changes.</summary>
    internal static JsValue BuildHtmlCollection(JsRealm realm, Node root, Func<IReadOnlyList<Element>> source)
        => JsValue.Object(CollectionsBindings.HTMLCollectionProperties.Wrap(realm, HtmlCollectionPrototype(realm), new(root, source)));

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<JsRealm, JsObject> NodeListProtos = new();

    internal static JsObject NodeListPrototype(JsRealm realm)
    {
        if (NodeListProtos.TryGetValue(realm, out var proto))
        {
            return proto;
        }
        // Reuse the global NodeList.prototype (installed by EventTargetBinding) so
        // `list instanceof NodeList` holds, then augment it with the interface
        // members.
        proto = realm.GlobalObject.Get("NodeList") is { IsObject: true } ctor
                && ctor.AsObject.Get("prototype") is { IsObject: true } p
            ? p.AsObject
            : new JsObject(realm.ObjectPrototype);
        proto.DefineOwnProperty(Starling.Js.Intrinsics.SymbolCtor.ToStringTag,
            PropertyDescriptor.Data(JsValue.String("NodeList"), writable: false, enumerable: false, configurable: true));
        // length is a read-only accessor on the prototype (WebIDL interface
        // attribute, not an own property of the instance).
        EventTargetBinding.DefineAccessor(realm, proto, "length",
            (thisV, _) => JsValue.Number(IdlInterfaces.Unwrap<DomNodeList>(thisV)?.Length ?? 0));
        EventTargetBinding.DefineMethod(realm, proto, "item", (thisV, args) =>
            IdlInterfaces.Unwrap<DomNodeList>(thisV) is { } c && args.Length > 0
                ? IdlMarshal.Wrap(realm, c.Item((int)JsValue.ToNumber(args[0]))) : JsValue.Null, length: 1);

        IdlInterfaces.ArrayValueIterable(realm, proto);

        NodeListProtos.Add(realm, proto);
        return proto;
    }

    /// <summary>A live NodeList over the nodes yielded by <paramref name="source"/>.</summary>
    internal static JsValue BuildNodeList(JsRealm realm, Func<IReadOnlyList<Node>> source)
        => JsValue.Object(CollectionsBindings.NodeListProperties.Wrap(realm, NodeListPrototype(realm), new(source)));

    private static void InstallCharacterData(JsRealm realm)
    {
        // CharacterData prototype inherits from Node.prototype.
        var cdProto = new JsObject(realm.NodePrototype!);
        realm.CharacterDataPrototype = cdProto;

        // CharacterData interface constructor (illegal per spec — abstract type).
        var cdCtor = new JsNativeFunction(realm, "CharacterData", 0, (_, _) =>
            throw new JsThrow(realm.NewTypeError("Illegal constructor")), isConstructor: false);
        cdCtor.SetPrototypeOf(realm.NodeConstructor!);
        cdCtor.DefineOwnProperty("prototype",
            PropertyDescriptor.Data(JsValue.Object(cdProto), writable: false, enumerable: false, configurable: false));
        cdProto.DefineOwnProperty("constructor",
            PropertyDescriptor.Data(JsValue.Object(cdCtor), writable: true, enumerable: false, configurable: true));
        IdlInterfaces.DefineClassString(cdProto, "CharacterData");
        realm.GlobalObject.DefineOwnProperty("CharacterData",
            PropertyDescriptor.Data(JsValue.Object(cdCtor), writable: true, enumerable: false, configurable: true));

        // Text prototype inherits from CharacterData.prototype.
        var textProto = new JsObject(cdProto);
        realm.TextPrototype = textProto;

        var textCtor = new JsNativeFunction(realm, "Text", 1, (newTarget, args) =>
        {
            IdlInterfaces.RequireNew(realm, newTarget, "Text");
            var prototype = IdlInterfaces.NewTargetPrototype(realm, newTarget, "Text", textProto);
            var text = WindowBinding.AssociatedDocument(realm).CreateTextNode(OptionalData(realm, args));
            return JsValue.Object(DomWrappers.WrapWithProto(realm, text, prototype));
        }, isConstructor: true);
        textCtor.SetPrototypeOf(cdCtor);
        textCtor.DefineOwnProperty("prototype",
            PropertyDescriptor.Data(JsValue.Object(textProto), writable: false, enumerable: false, configurable: false));
        textProto.DefineOwnProperty("constructor",
            PropertyDescriptor.Data(JsValue.Object(textCtor), writable: true, enumerable: false, configurable: true));
        IdlInterfaces.DefineClassString(textProto, "Text");
        realm.TextConstructor = textCtor;
        realm.GlobalObject.DefineOwnProperty("Text",
            PropertyDescriptor.Data(JsValue.Object(textCtor), writable: true, enumerable: false, configurable: true));

        // CDATASection prototype inherits from Text.prototype (DOM §4.12).
        var cdataProto = new JsObject(textProto);
        var cdataCtor = MakeIllegalCtor(realm, "CDATASection");
        cdataCtor.SetPrototypeOf(textCtor);
        cdataCtor.DefineOwnProperty("prototype",
            PropertyDescriptor.Data(JsValue.Object(cdataProto), writable: false, enumerable: false, configurable: false));
        cdataProto.DefineOwnProperty("constructor",
            PropertyDescriptor.Data(JsValue.Object(cdataCtor), writable: true, enumerable: false, configurable: true));
        IdlInterfaces.DefineClassString(cdataProto, "CDATASection");
        CDataSectionPrototypes.AddOrUpdate(realm, cdataProto);
        realm.GlobalObject.DefineOwnProperty("CDATASection",
            PropertyDescriptor.Data(JsValue.Object(cdataCtor), writable: true, enumerable: false, configurable: true));

        // Comment prototype inherits from CharacterData.prototype.
        var commentProto = new JsObject(cdProto);
        realm.CommentPrototype = commentProto;
        var commentCtor = new JsNativeFunction(realm, "Comment", 1, (newTarget, args) =>
        {
            IdlInterfaces.RequireNew(realm, newTarget, "Comment");
            var prototype = IdlInterfaces.NewTargetPrototype(realm, newTarget, "Comment", commentProto);
            var comment = WindowBinding.AssociatedDocument(realm).CreateComment(OptionalData(realm, args));
            return JsValue.Object(DomWrappers.WrapWithProto(realm, comment, prototype));
        }, isConstructor: true);
        commentCtor.SetPrototypeOf(cdCtor);
        commentCtor.DefineOwnProperty("prototype",
            PropertyDescriptor.Data(JsValue.Object(commentProto), writable: false, enumerable: false, configurable: false));
        commentProto.DefineOwnProperty("constructor",
            PropertyDescriptor.Data(JsValue.Object(commentCtor), writable: true, enumerable: false, configurable: true));
        IdlInterfaces.DefineClassString(commentProto, "Comment");
        realm.CommentConstructor = commentCtor;
        realm.GlobalObject.DefineOwnProperty("Comment",
            PropertyDescriptor.Data(JsValue.Object(commentCtor), writable: true, enumerable: false, configurable: true));

        // ProcessingInstruction prototype inherits from CharacterData.prototype.
        var piProto = new JsObject(cdProto);
        realm.ProcessingInstructionPrototype = piProto;
        var piCtor = new JsNativeFunction(realm, "ProcessingInstruction", 1, (newTarget, args) =>
        {
            IdlInterfaces.RequireNew(realm, newTarget, "ProcessingInstruction");
            IdlMarshal.RequireArguments(realm, args, 1, null, "ProcessingInstruction");
            var prototype = IdlInterfaces.NewTargetPrototype(realm, newTarget, "ProcessingInstruction", piProto);
            var target = IdlMarshal.ToDomString(realm, args[0]);
            var data = args.Length > 1 && !args[1].IsUndefined ? IdlMarshal.ToDomString(realm, args[1]) : "";
            try
            {
                var instruction = WindowBinding.AssociatedDocument(realm).CreateProcessingInstruction(target, data);
                return JsValue.Object(DomWrappers.WrapWithProto(realm, instruction, prototype));
            }
            catch (DomException ex)
            {
                throw DomExceptionBinding.Throw(realm, ex.Name, ex.Message);
            }
        }, isConstructor: true);
        piCtor.SetPrototypeOf(cdCtor);
        piCtor.DefineOwnProperty("prototype",
            PropertyDescriptor.Data(JsValue.Object(piProto), writable: false, enumerable: false, configurable: false));
        piProto.DefineOwnProperty("constructor",
            PropertyDescriptor.Data(JsValue.Object(piCtor), writable: true, enumerable: false, configurable: true));
        IdlInterfaces.DefineClassString(piProto, "ProcessingInstruction");
        realm.GlobalObject.DefineOwnProperty("ProcessingInstruction",
            PropertyDescriptor.Data(JsValue.Object(piCtor), writable: true, enumerable: false, configurable: true));

        // DocumentFragment inherits from Node.prototype.
        var dfProto = new JsObject(realm.NodePrototype!);
        realm.DocumentFragmentPrototype = dfProto;
        var dfCtor = new JsNativeFunction(realm, "DocumentFragment", 0, (newTarget, _) =>
        {
            var prototype = IdlInterfaces.NewTargetPrototype(realm, newTarget, "DocumentFragment", dfProto);
            var doc = WindowBinding.AssociatedDocument(realm);
            return JsValue.Object(DomWrappers.WrapWithProto(realm, doc.CreateDocumentFragment(), prototype));
        }, isConstructor: true);
        dfCtor.SetPrototypeOf(realm.NodeConstructor!);
        dfCtor.DefineOwnProperty("prototype",
            PropertyDescriptor.Data(JsValue.Object(dfProto), writable: false, enumerable: false, configurable: false));
        dfProto.DefineOwnProperty("constructor",
            PropertyDescriptor.Data(JsValue.Object(dfCtor), writable: true, enumerable: false, configurable: true));
        IdlInterfaces.DefineClassString(dfProto, "DocumentFragment");
        realm.DocumentFragmentConstructor = dfCtor;
        realm.GlobalObject.DefineOwnProperty("DocumentFragment",
            PropertyDescriptor.Data(JsValue.Object(dfCtor), writable: true, enumerable: false, configurable: true));

        // DOM §4.8 ShadowRoot interface object. Only attachShadow creates an
        // instance.
        var shadowRootProto = new JsObject(dfProto);
        realm.ShadowRootPrototype = shadowRootProto;
        var shadowRootCtor = MakeIllegalCtor(realm, "ShadowRoot");
        shadowRootCtor.SetPrototypeOf(dfCtor);
        shadowRootCtor.DefineOwnProperty("prototype",
            PropertyDescriptor.Data(JsValue.Object(shadowRootProto), writable: false, enumerable: false, configurable: false));
        shadowRootProto.DefineOwnProperty("constructor",
            PropertyDescriptor.Data(JsValue.Object(shadowRootCtor), writable: true, enumerable: false, configurable: true));
        IdlInterfaces.DefineClassString(shadowRootProto, "ShadowRoot");
        realm.GlobalObject.DefineOwnProperty("ShadowRoot",
            PropertyDescriptor.Data(JsValue.Object(shadowRootCtor), writable: true, enumerable: false, configurable: true));

        // DocumentType inherits from Node.prototype.
        var dtProto = new JsObject(realm.NodePrototype!);
        realm.DocumentTypePrototype = dtProto;
        var dtCtor = new JsNativeFunction(realm, "DocumentType", 0, (_, _) =>
            throw new JsThrow(realm.NewTypeError("Illegal constructor")), isConstructor: false);
        dtCtor.SetPrototypeOf(realm.NodeConstructor!);
        dtCtor.DefineOwnProperty("prototype",
            PropertyDescriptor.Data(JsValue.Object(dtProto), writable: false, enumerable: false, configurable: false));
        dtProto.DefineOwnProperty("constructor",
            PropertyDescriptor.Data(JsValue.Object(dtCtor), writable: true, enumerable: false, configurable: true));
        IdlInterfaces.DefineClassString(dtProto, "DocumentType");
        realm.DocumentTypeConstructor = dtCtor;
        realm.GlobalObject.DefineOwnProperty("DocumentType",
            PropertyDescriptor.Data(JsValue.Object(dtCtor), writable: true, enumerable: false, configurable: true));
    }

    /// <summary>Shared argument parsing for <c>scroll()</c>/<c>scrollTo()</c>/
    /// <c>scrollBy()</c> on elements and on the window. Accepts the
    /// <c>(x, y)</c> overload and the <c>ScrollToOptions</c> dictionary
    /// (<c>left</c>/<c>top</c>/<c>behavior</c>); <c>behavior</c> is accepted
    /// and ignored — "smooth" is treated as instant (v1 non-goal). Omitted
    /// members keep the current offset (absolute) or contribute a zero delta
    /// (relative). Non-finite values normalize to 0 per CSSOM.</summary>
    internal static void ParseScrollArgs(JsValue[] args, bool relative, double currentX, double currentY,
        out double x, out double y)
    {
        double? left = null, top = null;
        if (args.Length >= 2 && !args[0].IsObject)
        {
            left = JsValue.ToNumber(args[0]);
            top = JsValue.ToNumber(args[1]);
        }
        else if (args.Length >= 1 && args[0].IsObject)
        {
            var o = args[0].AsObject;
            var l = o.Get("left");
            if (!l.IsUndefined)
            {
                left = JsValue.ToNumber(l);
            }

            var t = o.Get("top");
            if (!t.IsUndefined)
            {
                top = JsValue.ToNumber(t);
            }
        }
        var lx = left.GetValueOrDefault();
        var ty = top.GetValueOrDefault();
        if (!double.IsFinite(lx))
        {
            lx = 0;
        }

        if (!double.IsFinite(ty))
        {
            ty = 0;
        }

        if (relative)
        {
            x = currentX + lx;
            y = currentY + ty;
        }
        else
        {
            x = left.HasValue ? lx : currentX;
            y = top.HasValue ? ty : currentY;
        }
    }

    /// <summary>CSSOM View §7 element scroll()/scrollTo()/scrollBy(). The
    /// root element scrolls the viewport; a non-scroller terminates without
    /// effect (the spec's "no associated scrolling box" step).</summary>
    internal static JsValue ScrollElementTo(JsRealm realm, Element e, JsValue[] args, bool relative)
    {
        var host = WindowBinding.LayoutHostForRealm(realm);
        if (host is null)
        {
            return JsValue.Undefined;
        }

        var target = ElementScrolling.ScrollTargetOf(host, e);
        if (target == ScrollTarget.Unavailable)
        {
            return JsValue.Undefined;
        }

        if (target == ScrollTarget.Viewport)
        {
            var r = host.GetRootScrollMetrics();
            ParseScrollArgs(args, relative, r.ScrollLeft, r.ScrollTop, out var rx, out var ry);
            host.SetScrollDestination(null, rx, ry, relative);
            return JsValue.Undefined;
        }
        if (!host.TryGetScrollMetrics(e, out var m))
        {
            return JsValue.Undefined;
        }

        ParseScrollArgs(args, relative, m.ScrollLeft, m.ScrollTop, out var x, out var y);
        host.SetScrollDestination(e, x, y, relative);
        return JsValue.Undefined;
    }

    /// <summary>CSSOM View §7 dom-element-scrollintoview. Defaults are
    /// block:"start", inline:"nearest"; the boolean form maps true → block
    /// "start", false → block "end" (both inline "nearest"). behavior is
    /// accepted and treated as instant. Resolves the target rect, then walks
    /// each scrolling ancestor outward — innermost first, then the viewport —
    /// adjusting each offset just enough for the requested alignment.</summary>
    internal static JsValue ScrollIntoView(JsRealm realm, Element e, JsValue[] args)
    {
        var host = WindowBinding.LayoutHostForRealm(realm);
        if (host is null)
        {
            return JsValue.Undefined;
        }

        var blockAlign = ScrollAlign.Start;
        var inlineAlign = ScrollAlign.Nearest;
        if (args.Length > 0)
        {
            if (args[0].IsObject)
            {
                var o = args[0].AsObject;
                blockAlign = ParseScrollAlign(o.Get("block"), ScrollAlign.Start);
                inlineAlign = ParseScrollAlign(o.Get("inline"), ScrollAlign.Nearest);
            }
            else if (!JsValue.ToBoolean(args[0]))
            {
                blockAlign = ScrollAlign.End;
            }
        }

        ElementScrolling.IntoView(host, e, blockAlign, inlineAlign);
        return JsValue.Undefined;
    }

    private static ScrollAlign ParseScrollAlign(JsValue v, ScrollAlign fallback)
    {
        if (v.IsUndefined)
        {
            return fallback;
        }

        var s = JsValue.ToStringValue(v);
        // WebIDL would throw on an unknown enum value; the binding surface is
        // lenient and keeps the default instead.
        if (s.Equals("start", StringComparison.Ordinal))
        {
            return ScrollAlign.Start;
        }

        if (s.Equals("center", StringComparison.Ordinal))
        {
            return ScrollAlign.Center;
        }

        if (s.Equals("end", StringComparison.Ordinal))
        {
            return ScrollAlign.End;
        }

        if (s.Equals("nearest", StringComparison.Ordinal))
        {
            return ScrollAlign.Nearest;
        }

        return fallback;
    }

    /// <summary>The CSSStyleProperties object of an element's inline style
    /// (CSSOM §6.7.1 ElementCSSInlineStyle).</summary>
    internal static JsObject BuildInlineStyleDecl(JsRealm realm, Element element) =>
        CssomBinding.BuildDeclaration(realm, new InlineStyleDeclaration(element));

    private static string KebabToCamel(string kebab)
    {
        if (kebab.IndexOf('-') < 0)
        {
            return kebab;
        }

        var sb = new System.Text.StringBuilder(kebab.Length);
        var upper = false;
        foreach (var c in kebab)
        {
            if (c == '-') { upper = true; continue; }
            sb.Append(upper ? char.ToUpperInvariant(c) : c);
            upper = false;
        }
        return sb.ToString();
    }

    /// <summary>Public kebab→camel converter shared with <see cref="CssomBinding"/>.</summary>
    internal static string KebabToCamelPublic(string kebab) => KebabToCamel(kebab);

    // =====================================================================
    //                         Attr (WPT-05 DOM §4.9)
    // =====================================================================
    private static void InstallAttr(JsRealm realm)
    {
        // Attr.prototype inherits from Node.prototype (Attr is a Node subtype).
        var attrProto = new JsObject(realm.NodePrototype);
        realm.AttrPrototype = attrProto;

        EventTargetBinding.DefineAccessor(realm, attrProto, "namespaceURI",
            (thisV, _) => DomWrappers.UnwrapAttr(thisV) is { } a && a.Namespace is { } ns
                ? JsValue.String(ns) : JsValue.Null);

        // Attr constructor — illegal to call directly.
        var attrCtor = new JsNativeFunction(realm, "Attr", 0, (_, _) =>
            throw new JsThrow(realm.NewTypeError("Illegal constructor")), isConstructor: false);
        attrCtor.SetPrototypeOf(realm.NodeConstructor!);
        attrCtor.DefineOwnProperty("prototype",
            PropertyDescriptor.Data(JsValue.Object(attrProto), writable: false, enumerable: false, configurable: false));
        attrProto.DefineOwnProperty("constructor",
            PropertyDescriptor.Data(JsValue.Object(attrCtor), writable: true, enumerable: false, configurable: true));
        IdlInterfaces.DefineClassString(attrProto, "Attr");
        realm.AttrConstructor = attrCtor;
        realm.GlobalObject.DefineOwnProperty("Attr",
            PropertyDescriptor.Data(JsValue.Object(attrCtor), writable: true, enumerable: false, configurable: true));
    }

    // DOM §4.11/§4.14 Text and Comment constructors: `optional DOMString data = ""`,
    // so undefined takes the default. The node document is the current global's
    // associated Document.
    private static string OptionalData(JsRealm realm, JsValue[] args) =>
        args.Length > 0 && !args[0].IsUndefined ? IdlMarshal.ToDomString(realm, args[0]) : "";

    private static JsNativeFunction MakeIllegalCtor(JsRealm realm, string name) =>
        new JsNativeFunction(realm, name, 0,
            (_, _) => throw new JsThrow(realm.NewTypeError("Illegal constructor")),
            isConstructor: false);
}
