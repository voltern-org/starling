// SPDX-License-Identifier: Apache-2.0
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using Starling.Dom;
using Starling.Js.Runtime;

namespace Starling.Bindings;

/// <summary>
/// Runtime for <c>Generated/DeclarativeMembers.g.cs</c>.
/// A call selects an interface, then defines members on it. A member is not
/// defined when the object already has an own property of that name, so a
/// hand-written member keeps priority. The value rules of reflected attributes
/// are in <see cref="ReflectedAttributes"/>; this class converts script values.
/// </summary>
internal sealed class DeclarativeMembers(JsRealm realm)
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
        if (realm.GlobalObject.GetOwnPropertyDescriptor(name)?.Value is not { IsObject: true } interfaceObject
            || interfaceObject.AsObject.GetOwnPropertyDescriptor("prototype")?.Value is not { IsObject: true } prototype)
        {
            return false;
        }

        _interfaceObject = interfaceObject.AsObject;
        _target = prototype.AsObject;
        return true;
    }

    /// <summary>Selects the global object, which holds the members of a
    /// [Global] interface.</summary>
    public bool Global()
    {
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

    public void NullableStr(string name, string attr) =>
        Define(name, e => e.GetAttribute(attr) is { } s ? JsValue.String(s) : JsValue.Null,
            (e, v) =>
            {
                if (v.IsNull)
                {
                    e.RemoveAttribute(attr);
                }
                else
                {
                    Write(e, attr, ToDomString(v));
                }
            });

    public void UsvStr(string name, string attr) =>
        Define(name, e => JsValue.String(e.GetAttribute(attr) ?? ""), (e, v) => Write(e, attr, ToUsvString(v)));

    public void Url(string name, string attr) =>
        Define(name, e => JsValue.String(ResolveUrl(e, attr)), (e, v) => Write(e, attr, ToUsvString(v)));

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
            (e, v) => Changed(e, attr, () => ReflectedAttributes.SetLong(e, attr, ToLong(v))));

    public void NonNegativeLong(string name, string attr, double defaultValue) =>
        Define(name, e => JsValue.Number(ReflectedAttributes.GetNonNegativeLong(e, attr, defaultValue)),
            (e, v) => Changed(e, attr, () => ReflectedAttributes.SetNonNegativeLong(e, attr, ToLong(v))));

    public void UnsignedLong(string name, string attr, double defaultValue, double min = 0, double max = int.MaxValue) =>
        Define(name, e => JsValue.Number(ReflectedAttributes.GetUnsignedLong(e, attr, defaultValue, min, max)),
            (e, v) => Changed(e, attr, () => ReflectedAttributes.SetUnsignedLong(e, attr, (uint)ToLong(v), defaultValue)));

    public void PositiveUnsignedLong(string name, string attr, double defaultValue, bool fallback) =>
        Define(name, e => JsValue.Number(ReflectedAttributes.GetPositiveUnsignedLong(e, attr, defaultValue)),
            (e, v) => Changed(e, attr, () => ReflectedAttributes.SetPositiveUnsignedLong(e, attr, (uint)ToLong(v), defaultValue, fallback)));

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
                    list = JsValue.Object(NodeBindings.BuildDomTokenList(realm, e, e.TokenListFor(attr), attr));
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
            (thisV, _) =>
            {
                var e = Receiver(thisV, name);
                var cache = WrapperCache.GetValue(thisV.AsObject, static _ => new(StringComparer.Ordinal));
                if (ReflectedAttributes.GetElements(e, attr) is not { } elements)
                {
                    cache.Remove(name);
                    return JsValue.Null;
                }

                var items = new List<JsValue>(elements.Count);
                foreach (var element in elements)
                {
                    items.Add(JsValue.Object(DomWrappers.Wrap(realm, element)));
                }

                // The getter returns the same array until the elements change.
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

                array.PreventExtensions();
                var result = JsValue.Object(array);
                cache[name] = result;
                return result;
            },
            (thisV, args) =>
            {
                var e = Receiver(thisV, name);
                var v = args.Length > 0 ? args[0] : JsValue.Undefined;
                if (v.IsNullish)
                {
                    ReflectedAttributes.SetElements(e, attr, null);
                    return JsValue.Undefined;
                }

                if (!v.IsObject)
                {
                    throw new JsThrow(realm.NewTypeError($"Failed to set '{name}': the value is not iterable."));
                }

                var source = v.AsObject;
                double length = JsValue.ToNumber(source.Get("length"));
                var elements = new List<Element>();
                for (int i = 0; i < length; i++)
                {
                    elements.Add(DomWrappers.UnwrapElement(source.Get(i.ToString(CultureInfo.InvariantCulture)))
                        ?? throw new JsThrow(realm.NewTypeError($"Failed to set '{name}': an item is not an Element.")));
                }

                ReflectedAttributes.SetElements(e, attr, elements);
                return JsValue.Undefined;
            });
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

    private void Write(Element e, string attr, string value)
    {
        e.SetAttribute(attr, value);
        NodeBindings.AfterReflectedAttributeSet(realm, e, attr);
    }

    private void Changed(Element e, string attr, Action set)
    {
        try
        {
            set();
        }
        catch (DomException ex)
        {
            throw IdlMarshal.Translate(realm, ex);
        }

        NodeBindings.AfterReflectedAttributeSet(realm, e, attr);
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

    // The URL depends on the base URL of the document, which the realm holds.
    private string ResolveUrl(Element e, string attr)
    {
        if (e.GetAttribute(attr) is not { } value)
        {
            return "";
        }

        var baseUrl = Starling.Url.UrlParser.Parse(e.OwnerDocument is { } doc ? NodeBindings.DocumentBaseUri(realm, doc) : "");
        if (!baseUrl.IsOk)
        {
            return value;
        }

        var parsed = Starling.Url.UrlParser.Parse(value, baseUrl.Value);
        return parsed.IsOk ? parsed.Value.ToString() : value;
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
