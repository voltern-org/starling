// SPDX-License-Identifier: Apache-2.0
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using Starling.Dom;
using Starling.Js.Intrinsics;
using Starling.Js.Runtime;
using UrlComponents = Starling.Url.UrlComponents;
using UrlRecord = Starling.Url.Url;

namespace Starling.Bindings;

/// <summary>
/// Runtime for <c>Generated/DeclarativeMembers.g.cs</c>.
/// A call selects an interface, then defines members on it. A member is not
/// defined when the object already has an own property of that name, so a
/// hand-written member keeps priority. The value rules of reflected attributes
/// are in <see cref="ReflectedAttributes"/>; this class converts script values.
/// </summary>
internal sealed class DeclarativeMembers(JsRealm realm, string? onlyInterface)
{
    // Per-wrapper cache for [SameObject] DOMTokenList attributes and for the
    // identity rule of FrozenArray<Element> attributes.
    private static readonly ConditionalWeakTable<JsObject, Dictionary<string, JsValue>> WrapperCache = new();

    private JsObject? _interfaceObject;
    private JsObject _target = realm.GlobalObject;

    /// <summary>Selects the prototype of an interface. Returns false when
    /// Starling does not expose the interface, so its members are skipped.</summary>
    public bool Interface(string name)
    {
        if (onlyInterface is not null && onlyInterface != name)
        {
            return false;
        }

        if (realm.GlobalObject.GetOwnPropertyDescriptor(name)?.Value is { IsObject: true } interfaceObject
            && interfaceObject.AsObject.GetOwnPropertyDescriptor("prototype")?.Value is { IsObject: true } prototype)
        {
            _interfaceObject = interfaceObject.AsObject;
            _target = prototype.AsObject;
            return true;
        }

        // An interface with [LegacyNoInterfaceObject] has no global.
        if (IdlInterfaces.TryGetDefined(realm, name, out var hiddenObject, out var hiddenPrototype))
        {
            _interfaceObject = hiddenObject;
            _target = hiddenPrototype;
            return true;
        }

        return false;
    }

    /// <summary>True in a secure context, where the [SecureContext] members are installed.</summary>
    public bool IsSecureContext => IdlInterfaces.IsSecureContext(realm);

    /// <summary>Selects the global object, which holds the members of a
    /// [Global] interface.</summary>
    public bool Global(string name)
    {
        if (onlyInterface is not null && onlyInterface != name)
        {
            return false;
        }

        _interfaceObject = null;
        _target = realm.GlobalObject;
        return true;
    }

    private bool Free(string name) => _target.GetOwnPropertyDescriptor(name) is null;

    // ---- constants and event handlers -----------------------------------------

    public void Constant(string name, double value)
    {
        var descriptor = PropertyDescriptor.Data(JsValue.Number(value), writable: false, enumerable: true, configurable: false);
        if (_interfaceObject is { } interfaceObject && interfaceObject.GetOwnPropertyDescriptor(name) is null)
        {
            interfaceObject.DefineOwnProperty(name, descriptor);
        }

        if (Free(name))
        {
            _target.DefineOwnProperty(name, descriptor);
        }
    }

    /// <summary>Web IDL §3.7.3: the prototype's <c>@@unscopables</c> object, which
    /// keeps the named members out of <c>with</c> statement scopes.</summary>
    public void Unscopables(params string[] names)
    {
        var unscopables = new JsObject((JsObject?)null);
        foreach (string name in names)
        {
            unscopables.DefineOwnProperty(name, PropertyDescriptor.Data(JsValue.True, writable: true, enumerable: true, configurable: true));
        }

        _target.DefineOwnProperty(Starling.Js.Intrinsics.SymbolCtor.Unscopables,
            PropertyDescriptor.Data(JsValue.Object(unscopables), writable: false, enumerable: false, configurable: true));
    }

    public void Handler(string type, bool reflectWindow)
    {
        if (Free("on" + type))
        {
            EventTargetBinding.DefineEventHandlerAccessor(realm, _target, type, reflectWindow);
        }
    }

    // ---- reflected attributes ----------------------------------------------------

    public void Enumerated(string name, string attr, string[] keywords, string? missing, string invalid, string empty) =>
        Define(name, e => ReflectedAttributes.GetEnumerated(e, attr, keywords, missing, invalid, empty) is { } keyword
                ? JsValue.String(keyword) : JsValue.Null,
            (e, v) =>
            {
                if (missing is null && v.IsNullish)
                {
                    e.RemoveAttribute(attr);
                }
                else
                {
                    Write(e, attr, ToDomString(v));
                }
            });

    public void Str(string name, string attr) =>
        Define(name, e => JsValue.String(e.GetAttribute(attr) ?? ""), (e, v) => Write(e, attr, ToDomString(v)));

    // A string property in the Trusted Types sink table.
    public void TrustedSinkStr(string name, string attr) =>
        Define(name, e => JsValue.String(e.GetAttribute(attr) ?? ""),
            (e, v) => Write(e, attr, TrustedTypeSinks.Property(realm, e, name, v, nullAsEmpty: false)));

    // A URL property in the Trusted Types sink table.
    public void TrustedSinkUrl(string name, string attr) =>
        Define(name, e => JsValue.String(ResolveUrl(e, attr)),
            (e, v) => Write(e, attr, TrustedTypeSinks.Property(realm, e, name, v, nullAsEmpty: false)));

    public void NullableStr(string name, string attr) =>
        Define(name, e => e.GetAttribute(attr) is { } s ? JsValue.String(s) : JsValue.Null,
            (e, v) =>
            {
                if (v.IsNullish)
                {
                    e.RemoveAttribute(attr);
                }
                else
                {
                    Write(e, attr, ToDomString(v));
                }
            });

    // [LegacyNullToEmptyString] DOMString: null writes the empty string.
    public void StrNullToEmpty(string name, string attr) =>
        Define(name, e => JsValue.String(e.GetAttribute(attr) ?? ""), (e, v) => Write(e, attr, v.IsNull ? "" : ToDomString(v)));

    public void UsvStr(string name, string attr) =>
        Define(name, e => JsValue.String(e.GetAttribute(attr) ?? ""), (e, v) => Write(e, attr, ToUsvString(v)));

    public void Url(string name, string attr) =>
        Define(name, e => JsValue.String(ResolveUrl(e, attr)), (e, v) => Write(e, attr, ToUsvString(v)));

    // HTML §4.6.6: href is also the stringifier.
    public void HyperlinkHref(string name, string attr)
    {
        Url(name, attr);
        if (Free("toString"))
        {
            var toString = new JsNativeFunction(realm, "toString", 0,
                (thisV, _) => JsValue.String(ResolveUrl(Receiver(thisV, "toString"), attr)), isConstructor: false);
            _target.DefineOwnProperty("toString",
                PropertyDescriptor.Data(JsValue.Object(toString), writable: true, enumerable: true, configurable: true));
        }
    }

    // HTML §4.6.6: a URL decomposition member of a and area. Each access parses
    // href again. A setter that changes the URL writes href.
    public void HyperlinkPart(string name)
    {
        Func<UrlRecord, string> get = name switch
        {
            "origin" => UrlComponents.SerializedOrigin,
            "protocol" => UrlComponents.Protocol,
            "username" => u => u.Username ?? "",
            "password" => u => u.Password ?? "",
            "host" => UrlComponents.Host,
            "hostname" => u => u.Host ?? "",
            "port" => UrlComponents.Port,
            "pathname" => u => u.Path,
            "search" => UrlComponents.Search,
            "hash" => UrlComponents.Hash,
            _ => throw new ArgumentOutOfRangeException(nameof(name), name, "Not a HyperlinkElementUtils member."),
        };
        Func<UrlRecord, string, UrlRecord?>? set = name switch
        {
            "protocol" => UrlComponents.SetProtocol,
            "username" => UrlComponents.SetUsername,
            "password" => UrlComponents.SetPassword,
            "host" => UrlComponents.SetHost,
            "hostname" => UrlComponents.SetHostname,
            "port" => UrlComponents.SetPort,
            "pathname" => UrlComponents.SetPathname,
            "search" => UrlComponents.SetSearch,
            "hash" => UrlComponents.SetHash,
            _ => null,
        };
        if (!Free(name))
        {
            return;
        }

        EventTargetBinding.DefineAccessor(realm, _target, name,
            (thisV, _) => JsValue.String(HyperlinkUrl(Receiver(thisV, name)) is { } url ? get(url) : name == "protocol" ? ":" : ""),
            set is null ? null : (thisV, args) =>
            {
                var e = Receiver(thisV, name);
                string value = ToUsvString(args.Length > 0 ? args[0] : JsValue.Undefined);
                if (HyperlinkUrl(e) is { } url && set(url, value) is { } changed)
                {
                    Write(e, "href", changed.ToString());
                }

                return JsValue.Undefined;
            });
    }

    // HTML §4.10.18.6: an empty or missing action is the document's URL.
    public void ActionUrl(string name, string attr) =>
        Define(name,
            e => JsValue.String(e.GetAttribute(attr) is { Length: > 0 } ? ResolveUrl(e, attr) : DocumentUrl(e)),
            (e, v) => Write(e, attr, ToUsvString(v)));

    // HTML §4.2.3: base href resolves against the document's fallback base URL,
    // not against the base element itself.
    public void BaseHref(string name, string attr) =>
        Define(name,
            e =>
            {
                var value = e.GetAttribute(attr) ?? "";
                if (e.OwnerDocument is not { } document)
                {
                    return JsValue.String(value);
                }

                var parsed = Starling.Url.UrlParser.Parse(value, document.FallbackBaseUrl);
                return JsValue.String(parsed.IsOk ? parsed.Value.ToString() : value);
            },
            (e, v) => Write(e, attr, ToUsvString(v)));

    public void Meter(string name) =>
        Define(name, e => JsValue.Number(ReflectedAttributes.GetMeter(e, name)),
            (e, v) => Write(e, name, Format(ToDouble(v))));

    // HTML §4.8.4.3, §4.10.5.1.20. The rendered size excludes border
    // and padding. Without a box, each dimension falls back independently.
    public void RenderedDimension(string name, string attr) =>
        Define(name,
            e =>
            {
                if (!HtmlImageElements.IsImage(e) && !HtmlImageElements.IsImageButton(e))
                {
                    return JsValue.Number(0);
                }

                if (WindowBinding.LayoutHostForRealm(realm) is { } host && host.TryGetBoxSizes(e, out var size))
                {
                    return JsValue.Number(Math.Truncate(name == "width" ? size.ContentWidth : size.ContentHeight));
                }

                var natural = name == "width" ? HtmlImageElements.NaturalWidth(e) : HtmlImageElements.NaturalHeight(e);
                return JsValue.Number(ReflectedAttributes.GetNonNegativeLong(e, attr, natural));
            },
            (e, v) => Translating(() => ReflectedAttributes.SetUnsignedLong(e, attr, (uint)ToLong(v), 0)));

    public void Autocomplete(string name, string attr) =>
        Define(name, e => JsValue.String(ReflectedAttributes.GetAutocomplete(e)), (e, v) => Write(e, attr, ToDomString(v)));

    public void OptionLabel(string name, string attr) =>
        Define(name, e => JsValue.String(e.GetAttributeNS(null, attr) ?? HtmlFormControls.OptionText(e)), (e, v) => Write(e, attr, ToDomString(v)));

    public void OptionValue(string name, string attr) =>
        Define(name, e => JsValue.String(e.GetAttributeNS(null, attr) ?? HtmlFormControls.OptionText(e)), (e, v) => Write(e, attr, ToDomString(v)));

    // HTML §3.2.7: script reads and writes the [[CryptographicNonce]] slot. The
    // content attribute does not change.
    public void Nonce(string name) =>
        Define(name, e => JsValue.String(ReflectedAttributes.GetNonce(e)), (e, v) => ReflectedAttributes.SetNonce(e, ToDomString(v)));

    // HTML §16.3.1: [LegacyNullToEmptyString] DOMString members of Document that
    // reflect an attribute of the body element. Without a body element the getter
    // returns the empty string and the setter does nothing.
    public void BodyAttribute(string name, string attr)
    {
        if (!Free(name))
        {
            return;
        }

        EventTargetBinding.DefineAccessor(realm, _target, name,
            (thisV, _) => JsValue.String(BodyElement(DocumentReceiver(thisV, name))?.GetAttribute(attr) ?? ""),
            (thisV, args) =>
            {
                var document = DocumentReceiver(thisV, name);
                var v = args.Length > 0 ? args[0] : JsValue.Undefined;
                string value = v.IsNull ? "" : ToDomString(v);
                if (BodyElement(document) is { } body)
                {
                    Write(body, attr, value);
                }

                return JsValue.Undefined;
            });
    }

    public void Bool(string name, string attr) =>
        Define(name, e => JsValue.Boolean(e.HasAttribute(attr)),
            (e, v) =>
            {
                if (JsValue.ToBoolean(v))
                {
                    Write(e, attr, "");
                }
                else
                {
                    e.RemoveAttribute(attr);
                }
            });

    public void Long(string name, string attr, double defaultValue) =>
        Define(name, e => JsValue.Number(ReflectedAttributes.GetLong(e, attr, defaultValue)),
            (e, v) => Translating(() => ReflectedAttributes.SetLong(e, attr, ToLong(v))));

    public void TabIndex(string name, string attr) =>
        Define(name, e => JsValue.Number(ReflectedAttributes.GetTabIndex(e)),
            (e, v) => Translating(() => ReflectedAttributes.SetLong(e, attr, ToLong(v))));

    // (boolean or unrestricted double or DOMString)? hidden: a value that is not
    // null, a boolean or a number converts to a string. False, 0, NaN, null and
    // the empty string remove the attribute.
    public void Hidden(string name, string attr) =>
        Define(name,
            e => ReflectedAttributes.IsHiddenUntilFound(e) ? JsValue.String("until-found") : JsValue.Boolean(e.HasAttribute(attr)),
            (e, v) =>
            {
                string? value = v.IsNullish ? null
                    : v.IsBoolean ? (v.AsBool ? "" : null)
                    : v.IsNumber ? (v.AsNumber == 0 || double.IsNaN(v.AsNumber) ? null : "")
                    : ToDomString(v) is { Length: > 0 } s ? (Ascii.EqualsIgnoreCase(s, "until-found") ? "until-found" : "") : null;
                if (value is null)
                {
                    e.RemoveAttribute(attr);
                }
                else
                {
                    Write(e, attr, value);
                }
            });

    public void NonNegativeLong(string name, string attr, double defaultValue) =>
        Define(name, e => JsValue.Number(ReflectedAttributes.GetNonNegativeLong(e, attr, defaultValue)),
            (e, v) => Translating(() => ReflectedAttributes.SetNonNegativeLong(e, attr, ToLong(v))));

    public void UnsignedLong(string name, string attr, double defaultValue, double min = 0, double max = int.MaxValue) =>
        Define(name, e => JsValue.Number(ReflectedAttributes.GetUnsignedLong(e, attr, defaultValue, min, max)),
            (e, v) => Translating(() =>
            {
                var number = (uint)ToLong(v);
                if (e.LocalName == "canvas" && CanvasElements.ContextOf(e) is { IsPlaceholder: true })
                {
                    throw DomException.Create("InvalidStateError", "An OffscreenCanvas controls this canvas's dimensions.");
                }

                ReflectedAttributes.SetUnsignedLong(e, attr, number, defaultValue);
            }));

    public void PositiveUnsignedLong(string name, string attr, double defaultValue, bool fallback) =>
        Define(name, e => JsValue.Number(ReflectedAttributes.GetPositiveUnsignedLong(e, attr, defaultValue)),
            (e, v) => Translating(() => ReflectedAttributes.SetPositiveUnsignedLong(e, attr, (uint)ToLong(v), defaultValue, fallback)));

    public void Double(string name, string attr, double defaultValue) =>
        Define(name, e => JsValue.Number(ReflectedAttributes.GetDouble(e, attr, defaultValue)),
            (e, v) => Write(e, attr, Format(ToDouble(v))));

    // A double that is limited to only positive numbers ignores other values.
    public void PositiveDouble(string name, string attr, double defaultValue) =>
        Define(name, e => JsValue.Number(ReflectedAttributes.GetPositiveDouble(e, attr, defaultValue)),
            (e, v) =>
            {
                double d = ToDouble(v);
                if (d > 0)
                {
                    Write(e, attr, Format(d));
                }
            });

    // [SameObject, PutForwards=value] readonly attribute DOMTokenList.
    public void TokenList(string name, string attr)
    {
        if (!Free(name))
        {
            return;
        }

        EventTargetBinding.DefineAccessor(realm, _target, name,
            (thisV, _) =>
            {
                var e = Receiver(thisV, name);
                var cache = WrapperCache.GetValue(thisV.AsObject, static _ => new(StringComparer.Ordinal));
                if (!cache.TryGetValue(name, out var list))
                {
                    list = IdlInterfaces.Wrap(realm, e.TokenListFor(attr));
                    cache[name] = list;
                }

                return list;
            },
            (thisV, args) =>
            {
                Write(Receiver(thisV, name), attr, ToDomString(args.Length > 0 ? args[0] : JsValue.Undefined));
                return JsValue.Undefined;
            });
    }

    public void ElementRef(string name, string attr) =>
        Define(name,
            e => ReflectedAttributes.GetElement(e, attr) is { } target ? JsValue.Object(DomWrappers.Wrap(realm, target)) : JsValue.Null,
            (e, v) =>
            {
                if (v.IsNullish)
                {
                    ReflectedAttributes.SetElement(e, attr, null);
                    return;
                }

                ReflectedAttributes.SetElement(e, attr, DomWrappers.UnwrapElement(v)
                    ?? throw new JsThrow(realm.NewTypeError($"Failed to set '{name}': the value is not an Element.")));
            });

    public void ElementArray(string name, string attr)
    {
        if (!Free(name))
        {
            return;
        }

        EventTargetBinding.DefineAccessor(realm, _target, name,
            (thisV, _) => FrozenElements(thisV.AsObject, name, ReflectedAttributes.GetElements(Receiver(thisV, name), attr)),
            (thisV, args) =>
            {
                var e = Receiver(thisV, name);
                ReflectedAttributes.SetElements(e, attr, ToElements(name, args.Length > 0 ? args[0] : JsValue.Undefined));
                return JsValue.Undefined;
            });
    }

    // ---- ElementInternals ARIA storage --------------------------------------------

    public void InternalsAriaString(string name)
    {
        if (!Free(name))
        {
            return;
        }

        EventTargetBinding.DefineAccessor(realm, _target, name,
            (thisV, _) => InternalsReceiver(thisV, name).GetAriaString(name) is { } value ? JsValue.String(value) : JsValue.Null,
            (thisV, args) =>
            {
                var internals = InternalsReceiver(thisV, name);
                var v = args.Length > 0 ? args[0] : JsValue.Undefined;
                internals.SetAriaString(name, v.IsNullish ? null : ToDomString(v));
                return JsValue.Undefined;
            });
    }

    public void InternalsAriaElement(string name)
    {
        if (!Free(name))
        {
            return;
        }

        EventTargetBinding.DefineAccessor(realm, _target, name,
            (thisV, _) => InternalsReceiver(thisV, name).GetAriaElement(name) is { } element
                ? JsValue.Object(DomWrappers.Wrap(realm, element))
                : JsValue.Null,
            (thisV, args) =>
            {
                var internals = InternalsReceiver(thisV, name);
                var v = args.Length > 0 ? args[0] : JsValue.Undefined;
                internals.SetAriaElement(name, v.IsNullish
                    ? null
                    : DomWrappers.UnwrapElement(v) ?? throw new JsThrow(realm.NewTypeError($"Failed to set '{name}': the value is not an Element.")));
                return JsValue.Undefined;
            });
    }

    public void InternalsAriaElements(string name)
    {
        if (!Free(name))
        {
            return;
        }

        EventTargetBinding.DefineAccessor(realm, _target, name,
            (thisV, _) => FrozenElements(thisV.AsObject, name, InternalsReceiver(thisV, name).GetAriaElements(name)),
            (thisV, args) =>
            {
                var internals = InternalsReceiver(thisV, name);
                internals.SetAriaElements(name, ToElements(name, args.Length > 0 ? args[0] : JsValue.Undefined));
                return JsValue.Undefined;
            });
    }

    private ElementInternals InternalsReceiver(JsValue thisV, string name) =>
        IdlInterfaces.Unwrap<ElementInternals>(thisV)
        ?? throw new JsThrow(realm.NewTypeError($"Failed to access '{name}': Illegal invocation"));

    // A FrozenArray<Element>? getter returns the same array until the elements change.
    private JsValue FrozenElements(JsObject wrapper, string name, IReadOnlyList<Element>? elements)
    {
        var cache = WrapperCache.GetValue(wrapper, static _ => new(StringComparer.Ordinal));
        if (elements is null)
        {
            cache.Remove(name);
            return JsValue.Null;
        }

        var items = new List<JsValue>(elements.Count);
        foreach (var element in elements)
        {
            items.Add(JsValue.Object(DomWrappers.Wrap(realm, element)));
        }

        if (cache.TryGetValue(name, out var previous) && SameItems(previous.AsObject, items))
        {
            return previous;
        }

        var array = new JsArray(realm, items);
        for (int i = 0; i < items.Count; i++)
        {
            array.DefineOwnProperty(i.ToString(CultureInfo.InvariantCulture),
                PropertyDescriptor.Data(items[i], writable: false, enumerable: true, configurable: false));
        }

        // Web IDL FrozenArray: the array is frozen, length included.
        array.DefineOwnProperty("length",
            PropertyDescriptor.Data(JsValue.Number(items.Count), writable: false, enumerable: false, configurable: false));
        array.PreventExtensions();
        var result = JsValue.Object(array);
        cache[name] = result;
        return result;
    }

    private List<Element>? ToElements(string name, JsValue v)
    {
        if (v.IsNullish)
        {
            return null;
        }

        if (!v.IsObject)
        {
            throw new JsThrow(realm.NewTypeError($"Failed to set '{name}': the value is not iterable."));
        }

        // Web IDL "create a sequence from an iterable".
        var vm = realm.ActiveVm;
        var method = AbstractOperations.GetMethod(vm, v, SymbolCtor.Iterator);
        if (method.IsUndefined)
        {
            throw new JsThrow(realm.NewTypeError($"Failed to set '{name}': the value is not iterable."));
        }

        var iterator = AbstractOperations.Call(vm, method, v, []);
        if (!iterator.IsObject)
        {
            throw new JsThrow(realm.NewTypeError($"Failed to set '{name}': the iterator is not an object."));
        }

        var record = new IteratorRecord(iterator, AbstractOperations.Get(vm, iterator.AsObject, "next"), Done: false);
        var elements = new List<Element>();
        while (AbstractOperations.IteratorStep(realm, vm, ref record) is { } step)
        {
            elements.Add(DomWrappers.UnwrapElement(AbstractOperations.IteratorValue(vm, step))
                ?? throw new JsThrow(realm.NewTypeError($"Failed to set '{name}': an item is not an Element.")));
        }

        return elements;
    }

    // ---- plumbing ----------------------------------------------------------------

    private void Define(string name, Func<Element, JsValue> get, Action<Element, JsValue> set)
    {
        if (!Free(name))
        {
            return;
        }

        EventTargetBinding.DefineAccessor(realm, _target, name,
            (thisV, _) => get(Receiver(thisV, name)),
            (thisV, args) =>
            {
                set(Receiver(thisV, name), args.Length > 0 ? args[0] : JsValue.Undefined);
                return JsValue.Undefined;
            });
    }

    private Element Receiver(JsValue thisV, string name) =>
        DomWrappers.UnwrapElement(thisV)
        ?? throw new JsThrow(realm.NewTypeError($"Failed to access '{name}': Illegal invocation"));

    private static void Write(Element e, string attr, string value) => e.SetAttribute(attr, value);

    private void Translating(Action set)
    {
        try
        {
            set();
        }
        catch (DomException ex)
        {
            throw IdlMarshal.Translate(realm, ex);
        }
    }

    private static bool SameItems(JsObject previous, List<JsValue> items)
    {
        if (JsValue.ToNumber(previous.Get("length")) != items.Count)
        {
            return false;
        }

        for (int i = 0; i < items.Count; i++)
        {
            var p = previous.Get(i.ToString(CultureInfo.InvariantCulture));
            if (!p.IsObject || !ReferenceEquals(p.AsObject, items[i].AsObject))
            {
                return false;
            }
        }

        return true;
    }

    // HTML §2.6.1 reflecting a URL: the attribute parsed against the document base URL.
    private static string ResolveUrl(Element e, string attr)
    {
        if (e.GetAttribute(attr) is not { } value)
        {
            return "";
        }

        return e.OwnerDocument?.ResolveUrl(value)?.ToString() ?? value;
    }

    // HTML §4.6.6 "reinitialize url": href parsed against the document base URL,
    // or null when href is missing or does not parse.
    private static UrlRecord? HyperlinkUrl(Element e) =>
        e.GetAttribute("href") is { } value ? e.OwnerDocument?.ResolveUrl(value) : null;

    private string DocumentUrl(Element e) => e.OwnerDocument is { } doc ? WindowBinding.UrlFor(realm, doc) : "about:blank";

    private Document DocumentReceiver(JsValue thisV, string name) =>
        DomWrappers.UnwrapDocument(thisV)
        ?? throw new JsThrow(realm.NewTypeError($"Failed to access '{name}': Illegal invocation"));

    // HTML §3.1.5 "the body element": the first child of the html element that is
    // body or frameset. The legacy colors use it only when it is body.
    private static Element? BodyElement(Document document)
    {
        if (document.DocumentElement is not { LocalName: "html", Namespace: Element.HtmlNamespace } html)
        {
            return null;
        }

        for (var child = html.FirstElementChild; child is not null; child = child.NextElementSibling)
        {
            if (child is { LocalName: "body" or "frameset", Namespace: Element.HtmlNamespace })
            {
                return child.LocalName == "body" ? child : null;
            }
        }

        return null;
    }

    // ---- Web IDL conversions -------------------------------------------------------

    private string ToDomString(JsValue v)
    {
        if (v.IsSymbol)
        {
            throw new JsThrow(realm.NewTypeError("Cannot convert a Symbol value to a string"));
        }

        return AbstractOperations.ToStringJs(realm.ActiveVm, v);
    }

    // USVString: a lone surrogate becomes U+FFFD.
    private string ToUsvString(JsValue v)
    {
        string s = ToDomString(v);
        StringBuilder? sb = null;
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            bool lone = char.IsHighSurrogate(c)
                ? i + 1 >= s.Length || !char.IsLowSurrogate(s[i + 1])
                : char.IsLowSurrogate(c) && (i == 0 || !char.IsHighSurrogate(s[i - 1]));
            if (lone)
            {
                sb ??= new StringBuilder(s, 0, i, s.Length);
                sb.Append('\uFFFD');
            }
            else
            {
                sb?.Append(c);
            }
        }

        return sb?.ToString() ?? s;
    }

    private double ToNumber(JsValue v)
    {
        if (v.IsObject)
        {
            v = AbstractOperations.ToPrimitive(realm.ActiveVm, v, "number");
        }

        if (v.IsSymbol || v.IsBigInt)
        {
            throw new JsThrow(realm.NewTypeError("Cannot convert the value to a number"));
        }

        return JsValue.ToNumber(v);
    }

    // long: the number modulo 2^32, in the signed range. The cast to uint gives
    // the unsigned long conversion.
    private int ToLong(JsValue v)
    {
        double n = ToNumber(v);
        if (double.IsNaN(n) || double.IsInfinity(n))
        {
            return 0;
        }

        double m = Math.Truncate(n) % 4294967296.0;
        if (m < 0)
        {
            m += 4294967296.0;
        }

        return unchecked((int)(uint)m);
    }

    private double ToDouble(JsValue v)
    {
        double n = ToNumber(v);
        if (double.IsNaN(n) || double.IsInfinity(n))
        {
            throw new JsThrow(realm.NewTypeError("The provided double value is non-finite."));
        }

        return n;
    }

    private static string Format(double n) => JsValue.ToStringValue(JsValue.Number(n));
}
