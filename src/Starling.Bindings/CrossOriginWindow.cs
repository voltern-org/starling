// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Js.Intrinsics;
using Starling.Js.Runtime;

namespace Starling.Bindings;

/// <summary>
/// What script in one window sees of another window. A same-origin window is
/// the window itself. Another origin's window is a <see cref="CrossOriginWindow"/>
/// that exposes only the HTML cross-origin properties.
/// </summary>
internal static class WindowProxies
{
    private static readonly ConditionalWeakTable<JsRealm, ConditionalWeakTable<JsRealm, CrossOriginWindow>> Wrappers = [];

    /// <summary>The value that script in <paramref name="accessor"/> sees for the
    /// window of <paramref name="target"/>.</summary>
    public static JsObject For(JsRealm accessor, JsRealm target)
    {
        if (ReferenceEquals(accessor, target) || SameOrigin(accessor, target))
        {
            return target.GlobalObject;
        }

        var byAccessor = Wrappers.GetValue(target, static _ => []);
        return byAccessor.GetValue(accessor, a => new CrossOriginWindow(a, target));
    }

    /// <summary>HTML "same origin" for the documents of two windows.</summary>
    public static bool SameOrigin(JsRealm a, JsRealm b) => OriginOf(a) == OriginOf(b);

    public static Url.Origin OriginOf(JsRealm realm) => EnvironmentOrigins.Of(realm, WindowBinding.AssociatedDocument(realm));

    /// <summary>The top-level window above <paramref name="realm"/>, or the realm
    /// itself when it is not a frame. A loop, as script sets the nesting depth.</summary>
    public static JsRealm TopOf(JsRealm realm)
    {
        var current = realm;
        var visited = new HashSet<JsRealm>(ReferenceEqualityComparer.Instance);
        while (visited.Add(current) && IFrameBinding.ParentWindow(current) is { } parent)
        {
            current = parent;
        }

        return current;
    }

    public static JsRealm ParentOf(JsRealm realm) => IFrameBinding.ParentWindow(realm) ?? realm;
}

/// <summary>
/// HTML 7.2.1.3 cross-origin objects: a window of another origin. Script may
/// read <c>window</c>, <c>self</c>, <c>frames</c>, <c>location</c>, <c>closed</c>,
/// <c>length</c>, <c>top</c>, <c>opener</c> and <c>parent</c>, call <c>postMessage</c>,
/// <c>close</c>, <c>focus</c> and <c>blur</c>, and set <c>location</c>. Every other
/// access throws <c>SecurityError</c>.
/// </summary>
internal sealed class CrossOriginWindow : JsObject
{
    private static readonly string[] PropertyNames =
        ["window", "self", "location", "close", "closed", "focus", "blur", "frames", "length", "top", "opener", "parent", "postMessage"];

    private readonly JsRealm _accessor;
    private readonly JsRealm _target;
    private readonly Dictionary<string, JsNativeFunction> _methods = new(StringComparer.Ordinal);
    private CrossOriginLocation? _location;

    /// <summary>The realm of the window this object shows.</summary>
    internal JsRealm Target => _target;

    public CrossOriginWindow(JsRealm accessor, JsRealm target)
        : base(null)
    {
        DisableInlineCache();
        _accessor = accessor;
        _target = target;
    }

    public override bool Extensible => true;

    public override JsObject? GetPrototypeOf() => null;

    public override bool SetPrototypeOf(JsObject? proto) => proto is null;

    public override bool PreventExtensions() => false;

    public override JsValue Get(string name) => Value(name) ?? throw Denied(name);

    public override JsValue Get(JsSymbol symbol) => IsFallback(symbol) ? JsValue.Undefined : throw Denied(symbol.ToString());

    public override void Set(string name, JsValue value)
    {
        if (name != "location")
        {
            throw Denied(name);
        }

        Location().SetHref(value);
    }

    public override void Set(JsSymbol symbol, JsValue value) => throw Denied(symbol.ToString());

    public override bool Has(string name) => Value(name) is not null ? true : throw Denied(name);

    public override bool Has(JsSymbol symbol) => IsFallback(symbol) ? true : throw Denied(symbol.ToString());

    public override bool HasOwn(string name) => Has(name);

    public override bool HasOwn(JsSymbol symbol) => Has(symbol);

    // The VM reads and writes properties through these descriptors, so
    // location's setter must be a real accessor for assignment to navigate.
    public override PropertyDescriptor? GetOwnPropertyDescriptor(string name) => name switch
    {
        "location" => PropertyDescriptor.Accessor(
            Method("get location", 0, _ => JsValue.Object(Location())),
            Method("set location", 1, args =>
            {
                Location().SetHref(args.Length > 0 ? args[0] : JsValue.Undefined);
                return JsValue.Undefined;
            })),
        _ => Value(name) is { } value
            ? PropertyDescriptor.Data(value, writable: false, enumerable: false, configurable: true)
            : throw Denied(name),
    };

    public override PropertyDescriptor? GetOwnPropertyDescriptor(JsSymbol symbol) =>
        IsFallback(symbol)
            ? PropertyDescriptor.Data(JsValue.Undefined, writable: false, enumerable: false, configurable: true)
            : throw Denied(symbol.ToString());

    public override bool DefineOwnProperty(string name, PropertyDescriptor desc) => throw Denied(name);

    public override bool DefineOwnProperty(JsSymbol symbol, PropertyDescriptor desc) => throw Denied(symbol.ToString());

    protected override bool DefineOwnPropertyPartial(JsPropertyKey key, PropertyDescriptor desc, DescriptorFields present) =>
        throw Denied(key.IsString ? key.AsString : key.AsSymbol.ToString());

    public override bool Delete(string name) => throw Denied(name);

    public override bool Delete(JsSymbol symbol) => throw Denied(symbol.ToString());

    public override IEnumerable<string> Keys =>
        Enumerable.Range(0, IFrameBinding.ChildFrames(WindowBinding.AssociatedDocument(_target)).Count)
            .Select(static index => index.ToString(System.Globalization.CultureInfo.InvariantCulture))
            .Concat(PropertyNames).Append("then");

    public override IEnumerable<JsPropertyKey> OwnPropertyKeys =>
        Keys.Select(JsPropertyKey.String)
            .Concat([JsPropertyKey.Symbol(SymbolCtor.ToStringTag), JsPropertyKey.Symbol(SymbolCtor.HasInstance), JsPropertyKey.Symbol(SymbolCtor.IsConcatSpreadable)]);

    public override IEnumerable<string> EnumerableKeys() => [];

    // HTML "CrossOriginGetOwnPropertyHelper" and "CrossOriginPropertyFallback".
    // Null means the property is not cross-origin accessible.
    private JsValue? Value(string name) => name switch
    {
        "window" or "self" or "frames" => JsValue.Object(this),
        "location" => JsValue.Object(Location()),
        "closed" => JsValue.Boolean(JsValue.ToBoolean(_target.GlobalObject.Get("closed"))),
        "length" => JsValue.Number(IFrameBinding.ChildFrames(WindowBinding.AssociatedDocument(_target)).Count),
        "top" => JsValue.Object(WindowProxies.For(_accessor, WindowProxies.TopOf(_target))),
        "parent" => JsValue.Object(WindowProxies.For(_accessor, WindowProxies.ParentOf(_target))),
        "opener" => JsValue.Null,
        "postMessage" => JsValue.Object(Method(name, 1, args =>
        {
            MessagingBinding.PostToWindow(_accessor, _target, _accessor, args);
            return JsValue.Undefined;
        })),
        "focus" => JsValue.Object(Method(name, 0, _ =>
        {
            WindowBinding.FocusWindow(_target);
            return JsValue.Undefined;
        })),
        "close" or "blur" => JsValue.Object(Method(name, 0, _ => JsValue.Undefined)),
        "then" => JsValue.Undefined,
        _ => ChildIndex(name) is { } index && IFrameBinding.WindowOf(_target).Child(index) is { } child
            ? IFrameBinding.WindowValue(_accessor, child)
            : null,
    };

    // HTML WindowProxy [[GetOwnProperty]]: an array index names a document-tree child navigable.
    private static int? ChildIndex(string name) =>
        name.Length is > 0 and < 10 && (name == "0" || name[0] != '0')
            && int.TryParse(name, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var index)
            ? index
            : null;

    private static bool IsFallback(JsSymbol symbol) =>
        ReferenceEquals(symbol, SymbolCtor.ToStringTag) || ReferenceEquals(symbol, SymbolCtor.HasInstance) || ReferenceEquals(symbol, SymbolCtor.IsConcatSpreadable);

    // Each property returns one function object per accessor, as the standard's
    // cross-origin function cache requires.
    private JsNativeFunction Method(string name, int length, Func<JsValue[], JsValue> body)
    {
        if (!_methods.TryGetValue(name, out var function))
        {
            function = new JsNativeFunction(_accessor, name, length, (_, args) => body(args));
            _methods[name] = function;
        }

        return function;
    }

    private CrossOriginLocation Location() => _location ??= new CrossOriginLocation(_accessor, _target);

    private JsThrow Denied(string name) =>
        DomExceptionBinding.Throw(_accessor, "SecurityError", $"Blocked a frame from accessing '{name}' on a cross-origin window.");
}

/// <summary>HTML 7.2.1.3: a <c>Location</c> of another origin's window. Script may
/// set <c>href</c> and call <c>replace</c>; every other access throws <c>SecurityError</c>.</summary>
internal sealed class CrossOriginLocation : JsObject
{
    private readonly JsRealm _accessor;
    private readonly JsRealm _target;
    private JsNativeFunction? _replace;
    private JsNativeFunction? _getHref;
    private JsNativeFunction? _setHref;

    public CrossOriginLocation(JsRealm accessor, JsRealm target)
        : base(null)
    {
        DisableInlineCache();
        _accessor = accessor;
        _target = target;
    }

    public override bool Extensible => true;

    public override JsObject? GetPrototypeOf() => null;

    public override bool SetPrototypeOf(JsObject? proto) => proto is null;

    public override bool PreventExtensions() => false;

    public override JsValue Get(string name) => name switch
    {
        "replace" => JsValue.Object(_replace ??= new JsNativeFunction(_accessor, "replace", 1, (_, args) =>
        {
            Navigate(true, args.Length > 0 ? args[0] : JsValue.Undefined);
            return JsValue.Undefined;
        })),
        "then" => JsValue.Undefined,
        _ => throw Denied(name),
    };

    public override JsValue Get(JsSymbol symbol) => throw Denied(symbol.ToString());

    public override void Set(string name, JsValue value)
    {
        if (name != "href")
        {
            throw Denied(name);
        }

        SetHref(value);
    }

    internal void SetHref(JsValue value) => Navigate(false, value);

    public override void Set(JsSymbol symbol, JsValue value) => throw Denied(symbol.ToString());

    public override bool Has(string name) => name is "href" or "replace" or "then" ? true : throw Denied(name);

    public override bool Has(JsSymbol symbol) => throw Denied(symbol.ToString());

    public override bool HasOwn(string name) => Has(name);

    public override bool HasOwn(JsSymbol symbol) => Has(symbol);

    public override PropertyDescriptor? GetOwnPropertyDescriptor(string name) => name switch
    {
        "replace" or "then" => PropertyDescriptor.Data(Get(name), writable: false, enumerable: false, configurable: true),
        "href" => PropertyDescriptor.Accessor(
            _getHref ??= new JsNativeFunction(_accessor, "get href", 0, (_, _) => throw Denied("href")),
            _setHref ??= new JsNativeFunction(_accessor, "set href", 1, (_, args) =>
            {
                SetHref(args.Length > 0 ? args[0] : JsValue.Undefined);
                return JsValue.Undefined;
            })),
        _ => throw Denied(name),
    };

    public override PropertyDescriptor? GetOwnPropertyDescriptor(JsSymbol symbol) => throw Denied(symbol.ToString());

    public override bool DefineOwnProperty(string name, PropertyDescriptor desc) => throw Denied(name);

    public override bool DefineOwnProperty(JsSymbol symbol, PropertyDescriptor desc) => throw Denied(symbol.ToString());

    protected override bool DefineOwnPropertyPartial(JsPropertyKey key, PropertyDescriptor desc, DescriptorFields present) =>
        throw Denied(key.IsString ? key.AsString : key.AsSymbol.ToString());

    public override bool Delete(string name) => throw Denied(name);

    public override bool Delete(JsSymbol symbol) => throw Denied(symbol.ToString());

    public override IEnumerable<string> Keys => ["href", "replace", "then"];

    public override IEnumerable<JsPropertyKey> OwnPropertyKeys => Keys.Select(JsPropertyKey.String);

    public override IEnumerable<string> EnumerableKeys() => [];

    // HTML "Location-object navigate" on the target's navigable. The URL resolves
    // against the entry document, which is the caller's, and the target's
    // navigation rules decide the rest. A javascript: URL would run only for an
    // initiator of the target's origin, and the accessor never has it.
    private void Navigate(bool replace, JsValue value)
    {
        var text = IdlMarshal.ToUsvString(_accessor, value);
        var entry = WindowBinding.AssociatedDocument(_accessor);
        if (Url.UrlParser.Parse(text, entry.BaseUrl) is not { IsOk: true } parsed)
        {
            throw DomExceptionBinding.Throw(_accessor, "SyntaxError", $"'{text}' is not a valid URL.");
        }

        if (parsed.Value.Scheme == "javascript")
        {
            return;
        }

        if (!WindowBinding.LocationNavigate(_accessor, _target, WindowBinding.AssociatedDocument(_target), parsed.Value.ToString(), replace))
        {
            throw DomExceptionBinding.Throw(_accessor, "SecurityError", "The sandbox of this frame does not allow it to navigate that window.");
        }
    }

    private JsThrow Denied(string name) =>
        DomExceptionBinding.Throw(_accessor, "SecurityError", $"Blocked a frame from accessing '{name}' on a cross-origin location.");
}
