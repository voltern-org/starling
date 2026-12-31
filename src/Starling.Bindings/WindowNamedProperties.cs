// SPDX-License-Identifier: Apache-2.0
using Starling.Dom;
using Starling.Js.Intrinsics;
using Starling.Js.Runtime;

namespace Starling.Bindings;

/// <summary>
/// Web IDL §3.7.4 named properties object of <c>Window</c>
/// (<c>WindowProperties</c>), between <c>Window.prototype</c> and
/// <c>EventTarget.prototype</c>. Its own properties are HTML §7.2.2.3 "named
/// access on the Window object": a child navigable's name, the ID of an HTML
/// element and the name of an <c>embed</c>, <c>form</c>, <c>img</c> or
/// <c>object</c> element in the document tree. Window lacks
/// [LegacyOverrideBuiltIns], so the global's own properties and every
/// prototype property hide a name.
/// </summary>
internal sealed class WindowNamedProperties : JsObject
{
    private readonly JsRealm _realm;

    public WindowNamedProperties(JsRealm realm, JsObject eventTargetPrototype) : base(eventTargetPrototype)
    {
        _realm = realm;

        // Named properties appear and disappear with the document, outside
        // this object's storage.
        DisableInlineCache();
        base.DefineOwnProperty(SymbolCtor.ToStringTag,
            PropertyDescriptor.Data(JsValue.String("WindowProperties"), writable: false, enumerable: false, configurable: true));
    }

    private Document? _document;
    private int _documentGeneration;

    /// <summary>The Window's associated document, whose tree supplies the names.
    /// Null until the window is bound to a document.</summary>
    public Document? Document
    {
        get => _document;
        set
        {
            _document = value;
            _documentGeneration++;
        }
    }

    // A name no indexed element carries stays unexposed until the index gains
    // a name or the window gets another document. A name the index holds can
    // become exposed without that, as when its frame turns same origin.
    protected override long? NameAbsenceVersion(string name) =>
        _document is { } document && document.MayHaveNamedElement(name) ? null : NameAbsenceVersion();

    protected override long NameAbsenceVersion() =>
        ((long)_documentGeneration << 32) | (uint)(_document?.NamedElements.AddedNames ?? 0);

    public override PropertyDescriptor? GetOwnPropertyDescriptor(string name)
    {
        // HTML WindowProxy [[GetOwnProperty]]: an array index names a document-tree child navigable.
        if (Document is { } frameDocument && JsArray.IsArrayIndex(name, out var index))
        {
            var frames = IFrameBinding.ChildFrames(frameDocument);
            return index < (uint)frames.Count
                ? PropertyDescriptor.Data(IFrameBinding.ContentWindow(_realm, frames[(int)index]), writable: false, enumerable: true, configurable: true)
                : base.GetOwnPropertyDescriptor(name);
        }

        if (Document is { } document
            && document.MayHaveNamedElement(name)
            && IsVisible(name)
            && Lookup(document, name) is { IsNull: false } value)
        {
            return PropertyDescriptor.Data(value, writable: true, enumerable: false, configurable: true);
        }

        return base.GetOwnPropertyDescriptor(name);
    }

    public override JsValue Get(string name) =>
        GetOwnPropertyDescriptor(name) is { IsAccessor: false } own ? own.Value : base.Get(name);

    public override bool HasOwn(string name) => GetOwnPropertyDescriptor(name) is not null;

    // Web IDL §3.7.4.2-3: [[DefineOwnProperty]] and [[Delete]] return false.
    public override bool DefineOwnProperty(string name, PropertyDescriptor desc) => false;

    public override bool DefineOwnProperty(JsSymbol symbol, PropertyDescriptor desc) => false;

    protected override bool DefineOwnPropertyPartial(JsPropertyKey key, PropertyDescriptor desc, DescriptorFields present) => false;

    public override void Set(string name, JsValue value)
    {
    }

    public override void Set(JsSymbol symbol, JsValue value)
    {
    }

    public override bool Delete(string name) => false;

    public override bool Delete(JsSymbol symbol) => false;

    // Web IDL §3.7.4.4: an immutable prototype exotic object.
    public override bool SetPrototypeOf(JsObject? proto) => ReferenceEquals(proto, GetPrototypeOf());

    // Web IDL §3.7.4.5.
    public override bool PreventExtensions() => false;

    // Web IDL §3.10 "named property visibility algorithm" with the global object:
    // no own property of the global and no prototype property above it.
    private bool IsVisible(string name)
    {
        var global = _realm.GlobalObject;
        if (global.HasOwn(name))
        {
            return false;
        }

        for (var proto = global.GetPrototypeOf(); proto is not null; proto = proto.GetPrototypeOf())
        {
            if (proto is not WindowNamedProperties && proto.GetOwnPropertyDescriptor(name) is not null)
            {
                return false;
            }
        }

        return true;
    }

    // HTML §7.2.2.3: a name is supported when an element carries it, or when
    // the first child navigable with that target name is same origin (the
    // "document-tree child navigable target name property set"). A supported
    // name reads as the first such navigable's WindowProxy, even a cross-origin
    // one, else as its one element or an HTMLCollection. Only several matches
    // need the tree walk that puts them in tree order.
    private JsValue Lookup(Document document, string name)
    {
        if (document.NamedElements.SingleCandidate(name) is { } single)
        {
            var isNamedObject = IsNamedObject(single, name);
            if (IsChildNavigableNamed(single, name) && FrameWindow(single, out var sameOrigin) is { IsNull: false } window
                && (sameOrigin || isNamedObject))
            {
                return window;
            }

            return isNamedObject ? IdlMarshal.Wrap(_realm, single) : JsValue.Null;
        }

        var candidates = new List<Element>();
        document.NamedElements.CollectCandidates(name, candidates);
        Element? navigable = null;
        Element? namedObject = null;
        var navigables = 0;
        var namedObjects = 0;
        foreach (var candidate in candidates)
        {
            if (IsChildNavigableNamed(candidate, name))
            {
                navigable ??= candidate;
                navigables++;
            }

            if (IsNamedObject(candidate, name))
            {
                namedObject ??= candidate;
                namedObjects++;
            }
        }

        if (navigables > 1)
        {
            navigable = FirstChildNavigable(document, name);
        }

        if (navigable is not null && FrameWindow(navigable, out var navigableSameOrigin) is { IsNull: false } frameWindow
            && (navigableSameOrigin || namedObjects > 0))
        {
            return frameWindow;
        }

        return namedObjects > 1
            ? NodeBindings.BuildHtmlCollection(_realm, () => NamedObjects(document, name))
            : IdlMarshal.Wrap(_realm, namedObject);
    }

    private static Element? FirstChildNavigable(Document document, string name)
    {
        foreach (var node in document.Descendants())
        {
            if (node is Element { Namespace: Element.HtmlNamespace } element && IsChildNavigableNamed(element, name))
            {
                return element;
            }
        }

        return null;
    }

    private static bool IsChildNavigableNamed(Element element, string name) =>
        element.GetAttributeNS(null, "name") == name
        && IFrameBinding.IsFrameElement(element);

    private static bool IsNamedObject(Element element, string name) =>
        element.GetAttributeNS(null, "id") == name
        || (element.LocalName is "embed" or "form" or "img" or "object" && element.GetAttributeNS(null, "name") == name);

    private static List<Element> NamedObjects(Document document, string name)
    {
        var result = new List<Element>();
        if (!document.MayHaveNamedElement(name))
        {
            return result;
        }

        foreach (var node in document.Descendants())
        {
            if (node is Element { Namespace: Element.HtmlNamespace } element && IsNamedObject(element, name))
            {
                result.Add(element);
            }
        }

        return result;
    }

    private JsValue FrameWindow(Element frame, out bool sameOrigin)
    {
        var context = IFrameBinding.EnsureContext(frame);
        IFrameBinding.EnsureContentWindow(_realm, context);
        if (context.Runtime is not { } runtime)
        {
            sameOrigin = false;
            return JsValue.Null;
        }

        sameOrigin = WindowProxies.SameOrigin(_realm, runtime.Realm);
        return JsValue.Object(WindowProxies.For(_realm, runtime.Realm));
    }
}
