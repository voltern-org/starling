using Starling.Dom;
using Starling.Dom.Events;
using Starling.Js.Runtime;

namespace Starling.Bindings;

/// <summary>
/// Reusable marshalling for the generated bindings — the analogue of Chromium's
/// NativeValueTraits (arguments) and ToV8Traits (return values). The generated
/// binding body stays thin: it converts arguments and the receiver through these
/// helpers, dispatches to the Starling DOM impl method, wraps the return, and
/// translates a <see cref="DomException"/> to a JS DOMException. No spec logic
/// lives in the generated body or here — it lives in the DOM impl.
/// </summary>
internal static class IdlMarshal
{
    // A later argument's getter may detach the buffer. Read the storage only
    // after all arguments have been converted, immediately before the typed call.
    internal readonly struct BufferSlice(JsArrayBuffer buffer, int offset, int length)
    {
        internal Span<byte> Bytes => buffer is null || buffer.IsDetached ? [] : buffer.GetSpan(offset, length);
        internal ReadOnlySpan<byte> ReadBytes => buffer is { IsShared: true } ? Bytes.ToArray() : Bytes;
    }

    internal static BufferSlice ToSharedBufferSource(JsRealm realm, JsValue value) =>
        (value.IsObject ? value.AsObject : null) switch
        {
            JsArrayBuffer { IsResizable: false } buffer => new(buffer, 0, buffer.ByteLength),
            JsDataView { Buffer.IsResizable: false } view => new(view.Buffer, view.ByteOffset, view.ViewByteLength),
            JsTypedArray { Buffer.IsResizable: false } view => new(view.Buffer, view.ByteOffset, view.ByteLength),
            _ => throw new JsThrow(realm.NewTypeError("Expected a fixed-length buffer source")),
        };

    internal static BufferSlice ToBufferSource(JsRealm realm, JsValue value) =>
        value.IsObject && value.AsObject is JsArrayBuffer { IsShared: true } or JsDataView { Buffer.IsShared: true } or JsTypedArray { Buffer.IsShared: true }
            ? throw new JsThrow(realm.NewTypeError("Expected a non-shared buffer source"))
            : ToSharedBufferSource(realm, value);

    internal static BufferSlice ToSharedUint8Array(JsRealm realm, JsValue value) =>
        value.IsObject && value.AsObject is JsTypedArray { Kind: JsTypedArrayKind.Uint8, Buffer: { IsResizable: false, IsImmutable: false } } view
            ? new(view.Buffer, view.ByteOffset, view.ByteLength)
            : throw new JsThrow(realm.NewTypeError("Expected a writable fixed-length Uint8Array"));

    /// <summary>Unwrap the receiver to <typeparamref name="T"/>, or throw a JS
    /// TypeError (illegal invocation).</summary>
    public static T Receiver<T>(JsRealm realm, JsValue thisV, string iface, string op) where T : class
    {
        if (Unwrap<T>(thisV) is { } host)
        {
            return host;
        }

        throw new JsThrow(realm.NewTypeError(
            $"Failed to execute '{op}' on '{iface}': Illegal invocation"));
    }

    /// <summary>Unwrap an element receiver that implements <paramref name="iface"/>, or throw a JS
    /// TypeError (illegal invocation).</summary>
    public static Element ElementReceiver(JsRealm realm, JsValue thisV, string iface, string op) =>
        Unwrap<Element>(thisV) is { } element && ElementInterfaces.Implements(element, iface)
            ? element
            : throw new JsThrow(realm.NewTypeError($"Failed to execute '{op}' on '{iface}': Illegal invocation"));

    /// <summary>Convert a required interface argument to a non-null
    /// <typeparamref name="T"/>, or throw a JS TypeError.</summary>
    public static T RequireInterface<T>(JsRealm realm, JsValue[] args, int index, string op, string typeName, int requiredCount)
        where T : class
    {
        if (args.Length < requiredCount)
        {
            throw new JsThrow(realm.NewTypeError(
                $"Failed to execute '{op}': {requiredCount} argument{(requiredCount == 1 ? "" : "s")} required, but only {args.Length} present."));
        }

        if (index < args.Length && Unwrap<T>(args[index]) is { } value && HasBrand(value, typeName))
        {
            return value;
        }

        throw new JsThrow(realm.NewTypeError(
            $"Failed to execute '{op}': parameter {index + 1} is not of type '{typeName}'."));
    }

    // HTML and MathML element interfaces share the Element implementation type, so
    // their brand is the element's interface rather than its C# type.
    private static bool HasBrand(object value, string typeName) =>
        value is not Element element
        || !(typeName.StartsWith("HTML", StringComparison.Ordinal) || typeName == "MathMLElement")
        || ElementInterfaces.Implements(element, typeName);

    /// <summary>Convert a nullable interface argument: a wrapped
    /// <typeparamref name="T"/>, or null when the argument is null/undefined, or a
    /// JS TypeError when it is some other non-null value.</summary>
    public static T? NullableInterface<T>(JsRealm realm, JsValue[] args, int index, string op, string typeName)
        where T : class
    {
        if (index >= args.Length || args[index].IsNull || args[index].IsUndefined)
        {
            return null;
        }

        if (Unwrap<T>(args[index]) is { } value && HasBrand(value, typeName))
        {
            return value;
        }

        throw new JsThrow(realm.NewTypeError(
            $"Failed to execute '{op}': parameter {index + 1} is not of type '{typeName}'."));
    }

    // An event target has its wrapper in DomWrappers. Every other implementation
    // object has it in IdlInterfaces.
    private static T? Unwrap<T>(JsValue value)
        where T : class =>
        IdlInterfaces.Unwrap<T>(value) ?? DomWrappers.UnwrapAs<T>(value)
        ?? (value.IsObject && value.AsObject is JsEventWrapper wrapper ? wrapper.HostEvent as T : null);

    /// <summary>Web IDL §3.7: an operation called with fewer arguments than its
    /// required count throws a TypeError.</summary>
    public static void RequireArguments(JsRealm realm, JsValue[] args, int count, string? iface, string member)
    {
        if (args.Length < count)
        {
            string target = iface is null ? "" : $" on '{iface}'";
            throw new JsThrow(realm.NewTypeError(
                $"Failed to execute '{member}'{target}: {count} argument{(count == 1 ? "" : "s")} required, but only {args.Length} present."));
        }
    }

    /// <summary>The argument at <paramref name="index"/>, or undefined when the
    /// caller passed fewer arguments.</summary>
    public static JsValue Argument(JsValue[] args, int index) => index < args.Length ? args[index] : JsValue.Undefined;

    /// <summary>Web IDL §3.2.21: converts a value to an interface type.</summary>
    public static T ToInterface<T>(JsRealm realm, JsValue value, string typeName)
        where T : class
    {
        var result = Unwrap<T>(value);
        return result is not null && HasBrand(result, typeName)
            ? result
            : throw new JsThrow(realm.NewTypeError($"The value is not of type '{typeName}'."));
    }

    /// <summary>Web IDL §3.2.23: null and undefined convert to null.</summary>
    public static T? ToNullableInterface<T>(JsRealm realm, JsValue value, string typeName)
        where T : class =>
        value.IsNullish ? null : ToInterface<T>(realm, value, typeName);

    /// <summary>Web IDL §3.2.10 DOMString.</summary>
    public static string ToDomString(JsRealm realm, JsValue value) => AbstractOperations.ToStringJs(realm, value);

    public static string[] DomStringArgs(JsRealm realm, JsValue[] args, int start)
    {
        var strings = new string[Math.Max(0, args.Length - start)];
        for (int i = 0; i < strings.Length; i++)
        {
            strings[i] = ToDomString(realm, args[start + i]);
        }

        return strings;
    }

    public static string ToByteString(JsRealm realm, JsValue value)
    {
        var text = ToDomString(realm, value);
        if (text.AsSpan().ContainsAnyExceptInRange('\0', '\u00ff'))
        {
            throw new JsThrow(realm.NewTypeError("ByteString contains a code unit above 255."));
        }

        return text;
    }

    public static string ToUsvString(JsRealm realm, JsValue value)
    {
        var text = ToDomString(realm, value);
        return text.AsSpan().ContainsAnyInRange('\ud800', '\udfff')
            ? System.Text.Encoding.UTF8.GetString(System.Text.Encoding.UTF8.GetBytes(text)) : text;
    }

    /// <summary>Web IDL §3.2.4.7 <c>unsigned long</c>. The result holds the 32
    /// bits in an <see cref="int"/>, so a value above 2^31 − 1 is negative.</summary>
    public static int ToUnsignedLong(JsRealm realm, JsValue value) => unchecked((int)AbstractOperations.ToUint32(realm, value));

    /// <summary>Web IDL §3.2.4.7 <c>[EnforceRange] unsigned long</c>: a TypeError for a
    /// value that is not finite or lies outside 0 to 2^32 − 1. The result holds the
    /// 32 bits in an <see cref="int"/>.</summary>
    public static int ToUnsignedLongEnforceRange(JsRealm realm, JsValue value)
    {
        var number = AbstractOperations.ToNumber(realm, value);
        if (!double.IsFinite(number))
        {
            throw new JsThrow(realm.NewTypeError("The value is not a finite number."));
        }

        number = Math.Truncate(number);
        if (number is < 0 or > uint.MaxValue)
        {
            throw new JsThrow(realm.NewTypeError("The value is outside the range of unsigned long."));
        }

        return unchecked((int)(uint)number);
    }

    /// <summary>Web IDL §3.2.4.10 <c>[EnforceRange] unsigned long long</c>: a TypeError
    /// for a value that is not finite or lies outside 0 to 2^53 − 1.</summary>
    public static ulong ToUnsignedLongLongEnforceRange(JsRealm realm, JsValue value)
    {
        var number = AbstractOperations.ToNumber(realm, value);
        if (!double.IsFinite(number))
        {
            throw new JsThrow(realm.NewTypeError("The value is not a finite number."));
        }

        number = Math.Truncate(number);
        if (number is < 0 or > 9007199254740991)
        {
            throw new JsThrow(realm.NewTypeError("The value is outside the range of unsigned long long."));
        }

        return (ulong)number;
    }

    /// <summary>Web IDL §3.2.4.5 <c>unsigned short</c>.</summary>
    public static int ToUnsignedShort(JsRealm realm, JsValue value) => unchecked((ushort)AbstractOperations.ToUint32(realm, value));

    /// <summary>Web IDL ConvertToInt for <c>[Clamp] unsigned short</c>: NaN is 0,
    /// other values clamp to 0–65535 and round half to even.</summary>
    public static int ToClampedUnsignedShort(JsRealm realm, JsValue value)
    {
        double number = AbstractOperations.ToNumber(realm, value);
        return double.IsNaN(number) ? 0 : (int)Math.Round(Math.Clamp(number, 0, ushort.MaxValue), MidpointRounding.ToEven);
    }

    public static double ToDouble(JsRealm realm, JsValue value)
    {
        double number = AbstractOperations.ToNumber(realm, value);
        return double.IsFinite(number)
            ? number
            : throw new JsThrow(realm.NewTypeError("The value is not a finite double."));
    }

    /// <summary>Web IDL §3.2.8: a restricted <c>float</c>. A value that is not
    /// finite, or that rounds to an infinite single, throws a TypeError.</summary>
    public static float ToFloat(JsRealm realm, JsValue value)
    {
        float number = (float)AbstractOperations.ToNumber(realm, value);
        return float.IsFinite(number)
            ? number
            : throw new JsThrow(realm.NewTypeError("The value is not a finite float."));
    }

    /// <summary>Web IDL §3.2.20 sequence&lt;T&gt;: converts each item as the iterator yields it,
    /// so a conversion error stops iteration before the next item is read.</summary>
    internal static List<T> ToSequence<T>(JsRealm realm, JsValue value, Func<JsValue, T> convert)
    {
        if (!value.IsObject)
        {
            throw new JsThrow(realm.NewTypeError("The value is not a sequence."));
        }

        var vm = realm.ActiveVm;
        var list = new List<T>();
        var iterator = AbstractOperations.GetIterator(realm, vm, value);
        while (AbstractOperations.IteratorStep(realm, vm, ref iterator) is { } step)
        {
            list.Add(convert(AbstractOperations.IteratorValue(vm, step)));
        }

        return list;
    }

    /// <summary>Web IDL §3.2.17: the object that holds the members of a
    /// dictionary, or null for null and undefined, which give a dictionary with
    /// no member.</summary>
    public static JsObject? ToDictionary(JsRealm realm, JsValue value, string typeName)
    {
        if (value.IsNullish)
        {
            return null;
        }

        return value.IsObject
            ? value.AsObject
            : throw new JsThrow(realm.NewTypeError($"The value is not of type '{typeName}'."));
    }

    public static JsValue DictionaryMember(JsRealm realm, JsObject? dictionary, string member) =>
        dictionary is null ? JsValue.Undefined : AbstractOperations.Get(realm.ActiveVm, dictionary, member);

    /// <summary>Web IDL §3.2.17: reads a required dictionary member.</summary>
    public static JsValue RequiredMember(JsRealm realm, JsObject? dictionary, string typeName, string member)
    {
        var value = DictionaryMember(realm, dictionary, member);
        return value.IsUndefined
            ? throw new JsThrow(realm.NewTypeError($"Failed to read the '{member}' property from '{typeName}': Required member is undefined."))
            : value;
    }

    /// <summary>Wrap a DOM object as a JS value, preserving wrapper identity, or
    /// null.</summary>
    public static JsValue Wrap<T>(JsRealm realm, T? target) where T : EventTarget =>
        target is { } t ? JsValue.Object(DomWrappers.Wrap(realm, t)) : JsValue.Null;

    /// <summary>Translate a DOM-layer exception to a thrown JS DOMException.</summary>
    public static JsThrow Translate(JsRealm realm, DomException ex) =>
        DomExceptionBinding.Throw(realm, ex.Name, ex.Message);

    /// <summary>Convert a required string argument via the spec ToString.</summary>
    public static string RequireString(JsRealm realm, JsValue[] args, int index, string op, int requiredCount)
    {
        if (args.Length < requiredCount)
        {
            throw new JsThrow(realm.NewTypeError(
                $"Failed to execute '{op}': {requiredCount} argument{(requiredCount == 1 ? "" : "s")} required, but only {args.Length} present."));
        }

        return ToDomString(realm, index < args.Length ? args[index] : JsValue.Undefined);
    }

    /// <summary>Convert a required nullable <c>DOMString?</c> argument: the
    /// argument must be present, but a null or undefined value becomes a C# null
    /// rather than the string "null". Everything else goes through the spec
    /// ToString.</summary>
    public static string? RequireNullableString(JsRealm realm, JsValue[] args, int index, string op, int requiredCount)
    {
        if (args.Length < requiredCount)
        {
            throw new JsThrow(realm.NewTypeError(
                $"Failed to execute '{op}': {requiredCount} argument{(requiredCount == 1 ? "" : "s")} required, but only {args.Length} present."));
        }

        if (index >= args.Length || args[index].IsNullish)
        {
            return null;
        }

        return ToDomString(realm, args[index]);
    }

    /// <summary>Convert a required <c>unsigned long</c> argument via the Web IDL
    /// integer conversion (ToUint32: ToNumber, then truncate toward zero modulo
    /// 2^32, with NaN and the infinities mapping to 0).</summary>
    public static uint RequireUnsignedLong(JsRealm realm, JsValue[] args, int index, string op, int requiredCount)
    {
        if (args.Length < requiredCount)
        {
            throw new JsThrow(realm.NewTypeError(
                $"Failed to execute '{op}': {requiredCount} argument{(requiredCount == 1 ? "" : "s")} required, but only {args.Length} present."));
        }

        return ToUint32(realm, index < args.Length ? args[index] : JsValue.Undefined, op);
    }

    // Web IDL ToUint32. Symbol and BigInt have no Number conversion and raise a
    // TypeError; everything else goes through ToNumber.
    private static uint ToUint32(JsRealm realm, JsValue v, string op)
    {
        if (v.IsSymbol || v.IsBigInt)
        {
            throw new JsThrow(realm.NewTypeError(
                $"Failed to execute '{op}': Cannot convert a {(v.IsSymbol ? "Symbol" : "BigInt")} value to a number."));
        }

        double n = JsValue.ToNumber(v);
        if (double.IsNaN(n) || double.IsInfinity(n))
        {
            return 0;
        }

        double mod = System.Math.Truncate(n) % 4294967296.0;   // 2^32
        if (mod < 0)
        {
            mod += 4294967296.0;
        }

        return (uint)mod;
    }

    /// <summary>Wrap a nullable string return as a JS string or null.</summary>
    public static JsValue WrapString(string? value) =>
        value is { } v ? JsValue.String(v) : JsValue.Null;

    /// <summary>Wrap a node sequence as a real JS Array of wrapped nodes. Starling
    /// returns these from querySelectorAll for .map/.filter ergonomics.</summary>
    public static JsValue WrapNodeArray(JsRealm realm, IEnumerable<Node> nodes)
    {
        var items = nodes.Select(n => JsValue.Object(DomWrappers.Wrap(realm, n))).Cast<JsValue>().ToList();
        return NodeBindings.MakeArray(realm, items);
    }

    /// <summary>A NodeList over <paramref name="list"/>, live when the list is.</summary>
    public static JsValue WrapNodeList(JsRealm realm, DomNodeList list) =>
        JsValue.Object(CollectionsBindings.NodeListProperties.Wrap(realm, NodeBindings.NodeListPrototype(realm), list));

    /// <summary>Web IDL static <c>NodeList</c>: a snapshot taken now, which later
    /// tree changes do not alter.</summary>
    public static JsValue WrapStaticNodeList<T>(JsRealm realm, IEnumerable<T> nodes)
        where T : Node
    {
        IReadOnlyList<Node> snapshot = nodes.ToList<Node>();
        return NodeBindings.BuildNodeList(realm, () => snapshot);
    }

    /// <summary>Wrap a live element source as an HTMLCollection (re-evaluated on
    /// access).</summary>
    public static JsValue WrapHtmlCollection(JsRealm realm, System.Func<IEnumerable<Element>> source) =>
        NodeBindings.BuildHtmlCollection(realm, () => source().ToList());

    /// <summary>Wrap an element source that depends only on the tree and attributes in
    /// the document of <paramref name="root"/> as an HTMLCollection.</summary>
    public static JsValue WrapHtmlCollection(JsRealm realm, Node root, System.Func<IEnumerable<Element>> source) =>
        NodeBindings.BuildHtmlCollection(realm, root, () => source().ToList());

    /// <summary>Web IDL §3.2.36 <c>FrozenArray&lt;T&gt;</c>: a frozen JS Array.</summary>
    public static JsValue FrozenArray(JsRealm realm, IReadOnlyList<JsValue> items)
    {
        var array = NodeBindings.MakeArray(realm, items).AsObject;
        foreach (var key in new List<JsPropertyKey>(array.OwnPropertyKeys))
        {
            if (array.GetOwnPropertyDescriptor(key) is { } d)
            {
                array.DefineOwnProperty(key, PropertyDescriptor.Data(d.Value, writable: false, enumerable: d.Enumerable, configurable: false));
            }
        }

        array.PreventExtensions();
        return JsValue.Object(array);
    }

    /// <summary>Wrap a string sequence as a real JS Array of strings.</summary>
    public static JsValue WrapStringArray(JsRealm realm, IEnumerable<string> strings)
    {
        var items = strings.Select(JsValue.String).Cast<JsValue>().ToList();
        return NodeBindings.MakeArray(realm, items);
    }

    /// <summary>Coerce a variadic (Node or DOMString)... argument list to nodes:
    /// a wrapped node stays a node, a string becomes a Text node in the context's
    /// document. Used by the ParentNode / ChildNode methods (append, before, ...).</summary>
    public static List<Node> NodeOrStringArgs(JsRealm realm, Node context, JsValue[] args, int start)
    {
        var doc = context.OwnerDocument ?? context as Document ?? new Document();
        var nodes = new List<Node>(System.Math.Max(0, args.Length - start));
        for (int i = start; i < args.Length; i++)
        {
            nodes.Add(DomWrappers.UnwrapNode(args[i]) is { } n ? n : doc.CreateTextNode(ToDomString(realm, args[i])));
        }

        return nodes;
    }
}
