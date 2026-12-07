// SPDX-License-Identifier: Apache-2.0

using System.Collections.Immutable;
using System.Numerics;
using Starling.Js.Runtime;

namespace Starling.Bindings;

/// <summary>
/// <c>WebAssembly.Tag</c>, <c>WebAssembly.Exception</c> and <c>WebAssembly.JSTag</c>
/// from the WebAssembly JavaScript Interface. Tags and exceptions live only on the
/// script side: a module cannot import or export a tag.
/// </summary>
internal static class WebAssemblyExceptionBinding
{
    public static void Install(JsRealm realm, JsObject wasm)
    {
        var tagProto = new JsObject(realm.ObjectPrototype);
        var exceptionProto = new JsObject(realm.ObjectPrototype);
        var jsTag = new WasmJsTagObject(tagProto);

        var tagCtor = new JsNativeFunction(realm, "Tag", 1, (newTarget, args) =>
        {
            IdlInterfaces.RequireNew(realm, newTarget, "WebAssembly.Tag");
            IdlMarshal.RequireArguments(realm, args, 1, null, "WebAssembly.Tag");
            var parameters = ToTagParameters(realm, args[0]);
            var prototype = IdlInterfaces.NewTargetPrototype(realm, newTarget, "WebAssembly.Tag", tagProto);
            return JsValue.Object(new WasmUserTagObject(prototype, parameters));
        }, isConstructor: true);
        WireConstructor(wasm, tagCtor, tagProto, "Tag");

        var exceptionCtor = new JsNativeFunction(realm, "Exception", 2, (newTarget, args) =>
        {
            IdlInterfaces.RequireNew(realm, newTarget, "WebAssembly.Exception");
            IdlMarshal.RequireArguments(realm, args, 2, null, "WebAssembly.Exception");
            var tag = ToTag(realm, args[0]);
            var payload = ToAnySequence(realm, args[1]);
            var options = IdlMarshal.ToDictionary(realm, IdlMarshal.Argument(args, 2), "ExceptionOptions");

            // The option is read for its side effects only. The spec lets the stack
            // stay undefined even when traceStack is true.
            IdlMarshal.DictionaryMember(realm, options, "traceStack");

            if (tag is not WasmUserTagObject userTag)
            {
                throw new JsThrow(realm.NewTypeError("WebAssembly.Exception cannot use WebAssembly.JSTag"));
            }

            var values = ToPayload(realm, userTag, payload);
            var prototype = IdlInterfaces.NewTargetPrototype(realm, newTarget, "WebAssembly.Exception", exceptionProto);
            return JsValue.Object(new WasmExceptionObject(prototype, userTag, values));
        }, isConstructor: true);
        WireConstructor(wasm, exceptionCtor, exceptionProto, "Exception");

        EventTargetBinding.DefineMethod(realm, exceptionProto, "getArg", (thisV, args) =>
        {
            var exception = RequireException(realm, thisV, "getArg");
            IdlMarshal.RequireArguments(realm, args, 2, "Exception", "getArg");
            var tag = ToTag(realm, args[0]);
            var index = (uint)IdlMarshal.ToUnsignedLongEnforceRange(realm, args[1]);
            if (!ReferenceEquals(exception.Tag, tag))
            {
                throw new JsThrow(realm.NewTypeError("WebAssembly.Exception tag does not match"));
            }

            if (index >= (uint)exception.Payload.Length)
            {
                throw new JsThrow(realm.NewRangeError("WebAssembly.Exception payload index out of range"));
            }

            return exception.Payload[(int)index].ToJsValue();
        }, length: 2);

        EventTargetBinding.DefineMethod(realm, exceptionProto, "is", (thisV, args) =>
        {
            var exception = RequireException(realm, thisV, "is");
            IdlMarshal.RequireArguments(realm, args, 1, "Exception", "is");
            return JsValue.Boolean(ReferenceEquals(exception.Tag, ToTag(realm, args[0])));
        }, length: 1);

        EventTargetBinding.DefineAccessor(realm, exceptionProto, "stack", (thisV, _) =>
        {
            RequireException(realm, thisV, "stack");
            return JsValue.Undefined;
        });

        EventTargetBinding.DefineAccessor(realm, wasm, "JSTag", (_, _) => JsValue.Object(jsTag));
    }

    private static void WireConstructor(JsObject wasm, JsNativeFunction ctor, JsObject proto, string name)
    {
        ctor.DefineOwnProperty("prototype",
            PropertyDescriptor.Data(JsValue.Object(proto), writable: false, enumerable: false, configurable: false));
        proto.DefineOwnProperty("constructor",
            PropertyDescriptor.Data(JsValue.Object(ctor), writable: true, enumerable: false, configurable: true));
        wasm.DefineOwnProperty(name,
            PropertyDescriptor.Data(JsValue.Object(ctor), writable: true, enumerable: false, configurable: true));
    }

    // TagType is a dictionary whose required "parameters" member is a sequence<ValueType>.
    private static ImmutableArray<WasmTagValueType> ToTagParameters(JsRealm realm, JsValue value)
    {
        var dictionary = IdlMarshal.ToDictionary(realm, value, "TagType");
        var parameters = IdlMarshal.RequiredMember(realm, dictionary, "TagType", "parameters");
        var builder = ImmutableArray.CreateBuilder<WasmTagValueType>();
        foreach (var item in ToAnySequence(realm, parameters))
        {
            builder.Add(ToValueType(realm, IdlMarshal.ToDomString(realm, item)));
        }

        return builder.ToImmutable();
    }

    private static WasmTagValueType ToValueType(JsRealm realm, string name) => name switch
    {
        "i32" => WasmTagValueType.I32,
        "i64" => WasmTagValueType.I64,
        "f32" => WasmTagValueType.F32,
        "f64" => WasmTagValueType.F64,
        "v128" => WasmTagValueType.V128,
        "externref" => WasmTagValueType.ExternRef,
        "anyfunc" => WasmTagValueType.FuncRef,
        _ => throw new JsThrow(realm.NewTypeError($"'{name}' is not a valid WebAssembly value type")),
    };

    private static List<JsValue> ToAnySequence(JsRealm realm, JsValue value)
    {
        if (!value.IsObject)
        {
            throw new JsThrow(realm.NewTypeError("The value is not a sequence."));
        }

        var items = new List<JsValue>();
        var vm = realm.ActiveVm;
        var iterator = AbstractOperations.GetIterator(realm, vm, value);
        while (AbstractOperations.IteratorStep(realm, vm, ref iterator) is { } step)
        {
            items.Add(AbstractOperations.IteratorValue(vm, step));
        }

        return items;
    }

    private static WasmTagObject ToTag(JsRealm realm, JsValue value) =>
        value.IsObject && value.AsObject is WasmTagObject tag
            ? tag
            : throw new JsThrow(realm.NewTypeError("The value is not of type 'WebAssembly.Tag'."));

    private static WasmExceptionObject RequireException(JsRealm realm, JsValue thisV, string member) =>
        thisV.IsObject && thisV.AsObject is WasmExceptionObject exception
            ? exception
            : throw new JsThrow(realm.NewTypeError($"Failed to execute '{member}' on 'WebAssembly.Exception': Illegal invocation"));

    private static ImmutableArray<WasmPayloadValue> ToPayload(JsRealm realm, WasmUserTagObject tag, List<JsValue> payload)
    {
        if (payload.Count != tag.Parameters.Length)
        {
            throw new JsThrow(realm.NewTypeError(
                $"WebAssembly.Exception payload has {payload.Count} values but the tag takes {tag.Parameters.Length}"));
        }

        var builder = ImmutableArray.CreateBuilder<WasmPayloadValue>(payload.Count);
        for (var i = 0; i < payload.Count; i++)
        {
            builder.Add(ToWebAssemblyValue(realm, payload[i], tag.Parameters[i]));
        }

        return builder.MoveToImmutable();
    }

    private static WasmPayloadValue ToWebAssemblyValue(JsRealm realm, JsValue value, WasmTagValueType type) => type switch
    {
        WasmTagValueType.I32 => new WasmPayloadValue.I32(AbstractOperations.ToInt32(realm, value)),
        WasmTagValueType.I64 => new WasmPayloadValue.I64(ToBigInt64(realm, value)),
        WasmTagValueType.F32 => new WasmPayloadValue.F32((float)AbstractOperations.ToNumber(realm, value)),
        WasmTagValueType.F64 => new WasmPayloadValue.F64(AbstractOperations.ToNumber(realm, value)),
        WasmTagValueType.ExternRef => new WasmPayloadValue.ExternRef(value),
        WasmTagValueType.FuncRef => new WasmPayloadValue.FuncRef(ToFuncRef(realm, value)),
        WasmTagValueType.V128 => throw new JsThrow(realm.NewTypeError("A v128 value cannot cross into JavaScript")),
        _ => throw new ArgumentOutOfRangeException(nameof(type), type, null),
    };

    // ECMAScript ToBigInt64: the BigInt modulo 2^64, read as a signed value.
    private static long ToBigInt64(JsRealm realm, JsValue value) =>
        unchecked((long)(ulong)(AbstractOperations.ToBigInt(realm, value) & ulong.MaxValue));

    private static JsObject? ToFuncRef(JsRealm realm, JsValue value)
    {
        if (value.IsNull)
        {
            return null;
        }

        return value.IsObject && WebAssemblyBinding.IsExportedFunction(value.AsObject)
            ? value.AsObject
            : throw new JsThrow(realm.NewTypeError("The value is not a WebAssembly function or null"));
    }
}

/// <summary>The value types a script-created tag may take, from the JS API ValueType enum.</summary>
internal enum WasmTagValueType
{
    I32,
    I64,
    F32,
    F64,
    V128,
    ExternRef,
    FuncRef,
}

/// <summary>A tag object. Its identity is the tag's identity: two tags match only
/// when they are the same object.</summary>
internal abstract class WasmTagObject(JsObject prototype) : JsObject(prototype);

/// <summary>A tag created by <c>new WebAssembly.Tag</c>.</summary>
internal sealed class WasmUserTagObject(JsObject prototype, ImmutableArray<WasmTagValueType> parameters)
    : WasmTagObject(prototype)
{
    public ImmutableArray<WasmTagValueType> Parameters { get; } = parameters;
}

/// <summary><c>WebAssembly.JSTag</c>: the tag of a JavaScript value thrown through wasm.
/// Script cannot build an exception with it.</summary>
internal sealed class WasmJsTagObject(JsObject prototype) : WasmTagObject(prototype);

internal sealed class WasmExceptionObject(
    JsObject prototype,
    WasmUserTagObject tag,
    ImmutableArray<WasmPayloadValue> payload) : JsObject(prototype)
{
    public WasmUserTagObject Tag { get; } = tag;

    /// <summary>One value per tag parameter, already coerced to that parameter's type.</summary>
    public ImmutableArray<WasmPayloadValue> Payload { get; } = payload;
}

/// <summary>A WebAssembly value held in an exception payload.</summary>
internal abstract record WasmPayloadValue
{
    private WasmPayloadValue()
    {
    }

    public abstract JsValue ToJsValue();

    public sealed record I32(int Value) : WasmPayloadValue
    {
        public override JsValue ToJsValue() => JsValue.Number(Value);
    }

    public sealed record I64(long Value) : WasmPayloadValue
    {
        public override JsValue ToJsValue() => JsValue.BigInt(new BigInteger(Value));
    }

    public sealed record F32(float Value) : WasmPayloadValue
    {
        public override JsValue ToJsValue() => JsValue.Number(Value);
    }

    public sealed record F64(double Value) : WasmPayloadValue
    {
        public override JsValue ToJsValue() => JsValue.Number(Value);
    }

    public sealed record ExternRef(JsValue Value) : WasmPayloadValue
    {
        public override JsValue ToJsValue() => Value;
    }

    /// <summary><see cref="Function"/> is null for a null reference.</summary>
    public sealed record FuncRef(JsObject? Function) : WasmPayloadValue
    {
        public override JsValue ToJsValue() => Function is null ? JsValue.Null : JsValue.Object(Function);
    }
}
