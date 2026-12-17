// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Js.Intrinsics;
using Starling.Js.Runtime;

namespace Starling.Js.Modules;

/// <summary>
/// Source phase imports, %AbstractModuleSource%: the abstract base of module
/// source objects. It is not a global; hosts reach it here (test262 exposes it
/// as <c>$262.AbstractModuleSource</c>).
/// </summary>
public static class AbstractModuleSource
{
    private static readonly ConditionalWeakTable<JsRealm, JsObject> Intrinsics = new();

    private sealed class SourceObject(JsObject prototype, string className) : JsObject(prototype)
    {
        public string ClassName { get; } = className;
    }

    internal static JsObject CreateSource(JsRealm realm, string className)
    {
        var prototype = new JsObject(GetIntrinsic(realm).Get("prototype").AsObject);
        return new SourceObject(prototype, className);
    }

    /// <summary>The realm's %AbstractModuleSource% constructor, created on first
    /// use.</summary>
    public static JsObject GetIntrinsic(JsRealm realm)
    {
        ArgumentNullException.ThrowIfNull(realm);
        return Intrinsics.GetValue(realm, Create);
    }

    private static JsObject Create(JsRealm realm)
    {
        var proto = realm.NewOrdinaryObject();
        var ctor = new JsNativeFunction(realm, "AbstractModuleSource", 0,
            (_, _) => throw new JsThrow(realm.NewTypeError("AbstractModuleSource is not constructible")),
            isConstructor: true);
        ctor.DefineOwnProperty("prototype",
            PropertyDescriptor.Data(JsValue.Object(proto), writable: false, enumerable: false, configurable: false));
        proto.DefineOwnProperty("constructor",
            PropertyDescriptor.Data(JsValue.Object(ctor), writable: true, enumerable: false, configurable: true));

        // get %AbstractModuleSource%.prototype[@@toStringTag]: the receiver's
        // [[ModuleSourceClassName]], or undefined when it has none.
        var tagGetter = new JsNativeFunction(realm, "get [Symbol.toStringTag]", 0,
            (receiver, _) => receiver.AsObjectOrNull is SourceObject source
                ? JsValue.String(source.ClassName)
                : JsValue.Undefined, isConstructor: false);
        proto.DefineOwnProperty(SymbolCtor.ToStringTag,
            PropertyDescriptor.Accessor(tagGetter, setter: null, enumerable: false, configurable: true));
        return ctor;
    }
}
