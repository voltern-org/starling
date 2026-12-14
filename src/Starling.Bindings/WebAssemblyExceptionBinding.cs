// SPDX-License-Identifier: Apache-2.0

using System.Collections.Immutable;
using System.Numerics;
using Starling.Js.Runtime;
using Starling.Wasm;

namespace Starling.Bindings;

/// <summary>
/// <c>WebAssembly.Tag</c>, <c>WebAssembly.Exception</c> and <c>WebAssembly.JSTag</c>
/// from the WebAssembly JavaScript Interface. The realm's runtime owns each tag.
/// </summary>
internal static class WebAssemblyExceptionBinding
{
    public static void Install(JsRealm realm, JsObject wasm, IWasmTags state)
    {
        var tagProto = state.TagPrototype;
        var exceptionProto = state.ExceptionPrototype;

        var tagCtor = new JsNativeFunction(realm, "Tag", 1, (newTarget, args) =>
        {
            IdlInterfaces.RequireNew(realm, newTarget, "WebAssembly.Tag");
            IdlMarshal.RequireArguments(realm, args, 1, null, "WebAssembly.Tag");
            var parameters = ToTagParameters(realm, args[0]);
            var prototype = IdlInterfaces.NewTargetPrototype(realm, newTarget, "WebAssembly.Tag", tagProto);
            return JsValue.Object(state.CreateTag(prototype, parameters));
        }, isConstructor: true);
        WebAssemblyBinding.WireConstructor(tagCtor, tagProto, "Tag");
        IdlInterfaces.DefineClassString(tagProto, "WebAssembly.Tag");
        wasm.DefineOwnProperty("Tag",
            PropertyDescriptor.Data(JsValue.Object(tagCtor), writable: true, enumerable: false, configurable: true));

        var exceptionCtor = new JsNativeFunction(realm, "Exception", 2, (newTarget, args) =>
        {
            IdlInterfaces.RequireNew(realm, newTarget, "WebAssembly.Exception");
            IdlMarshal.RequireArguments(realm, args, 2, null, "WebAssembly.Exception");
            var tag = ToTag(realm, args[0]);
            var payload = IdlMarshal.ToSequence(realm, args[1], item => item);
            var options = IdlMarshal.ToDictionary(realm, IdlMarshal.Argument(args, 2), "ExceptionOptions");

            // The option is read for its side effects only. The spec lets the stack
            // stay undefined even when traceStack is true.
            IdlMarshal.DictionaryMember(realm, options, "traceStack");

            // Web IDL reads new.target's prototype after converting the arguments
            // and before the constructor steps.
            var prototype = IdlInterfaces.NewTargetPrototype(realm, newTarget, "WebAssembly.Exception", exceptionProto);

            if (tag is not WasmUserTagObject userTag)
            {
                throw new JsThrow(realm.NewTypeError("WebAssembly.Exception cannot use WebAssembly.JSTag"));
            }

            var values = ToPayload(realm, userTag, payload);
            return JsValue.Object(new WasmExceptionObject(prototype, userTag, values));
        }, isConstructor: true);
        WebAssemblyBinding.WireConstructor(exceptionCtor, exceptionProto, "Exception");
        IdlInterfaces.DefineClassString(exceptionProto, "WebAssembly.Exception");
        wasm.DefineOwnProperty("Exception",
            PropertyDescriptor.Data(JsValue.Object(exceptionCtor), writable: true, enumerable: false, configurable: true));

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

            return exception.Payload[(int)index].ToJsValue(realm);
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

        EventTargetBinding.DefineAccessor(realm, wasm, "JSTag", (_, _) => JsValue.Object(state.JsTag));
    }

    private static ImmutableArray<WasmValueType> ToTagParameters(JsRealm realm, JsValue value)
    {
        var dictionary = IdlMarshal.ToDictionary(realm, value, "TagType");
        var parameters = IdlMarshal.RequiredMember(realm, dictionary, "TagType", "parameters");
        return [.. IdlMarshal.ToSequence(realm, parameters, item => ToValueType(realm, IdlMarshal.ToDomString(realm, item)))];
    }

    internal static WasmValueType ToValueType(JsRealm realm, string name) => name switch
    {
        "i32" => WasmValueType.I32,
        "i64" => WasmValueType.I64,
        "f32" => WasmValueType.F32,
        "f64" => WasmValueType.F64,
        "v128" => WasmValueType.V128,
        "externref" => WasmValueType.ExternRef,
        "anyfunc" => WasmValueType.FuncRef,
        _ => throw new JsThrow(realm.NewTypeError($"'{name}' is not a valid WebAssembly value type")),
    };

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

    internal static WasmPayloadValue ToWebAssemblyValue(JsRealm realm, JsValue value, WasmValueType type) => type switch
    {
        WasmValueType.I32 => new WasmPayloadValue.I32(WebAssemblyBinding.ToWasmI32(realm, value)),
        WasmValueType.I64 => new WasmPayloadValue.I64(WebAssemblyBinding.ToWasmI64(realm, value)),
        WasmValueType.F32 => new WasmPayloadValue.F32(WebAssemblyBinding.ToWasmF32(realm, value)),
        WasmValueType.F64 => new WasmPayloadValue.F64(WebAssemblyBinding.ToWasmF64(realm, value)),
        WasmValueType.ExternRef => new WasmPayloadValue.ExternRef(value),
        WasmValueType.FuncRef => new WasmPayloadValue.FuncRef(ToFuncRef(realm, value)),
        WasmValueType.V128 => throw new JsThrow(realm.NewTypeError("A v128 value cannot cross into JavaScript")),
        WasmValueType.Other => throw new JsThrow(realm.NewTypeError("The tag takes a value type that JavaScript cannot convert")),
        _ => throw new ArgumentOutOfRangeException(nameof(type), type, null),
    };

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

/// <summary>A WebAssembly value type as the JS API sees it.</summary>
internal enum WasmValueType
{
    I32,
    I64,
    F32,
    F64,
    V128,
    ExternRef,
    FuncRef,

    /// <summary>exnref, or another reference type that script cannot convert.</summary>
    Other,
}

/// <summary>Each runtime gives a tag one script object in its realm.</summary>
internal abstract class WasmTagObject : JsObject
{
    private readonly WasmtimeTag? _native;

    protected WasmTagObject(
        JsObject prototype, WasmRealmState owner, WasmtimeTag native, ImmutableArray<WasmValueType> parameters)
        : base(prototype)
    {
        Owner = owner;
        _native = native;
        Parameters = parameters;
    }

    protected WasmTagObject(
        JsObject prototype, ManagedWasmState owner, TagObj tag, ImmutableArray<WasmValueType> parameters)
        : base(prototype)
    {
        ManagedOwner = owner;
        ManagedTag = tag;
        Parameters = parameters;
    }

    public WasmRealmState? Owner { get; }
    public WasmtimeTag Native => _native ?? throw new InvalidOperationException("This tag has no Wasmtime handle.");
    public ManagedWasmState? ManagedOwner { get; }
    public TagObj? ManagedTag { get; }

    public ImmutableArray<WasmValueType> Parameters { get; }
}

/// <summary>Any tag but <c>WebAssembly.JSTag</c>: made by <c>new WebAssembly.Tag</c> or defined by a module.</summary>
internal sealed class WasmUserTagObject : WasmTagObject
{
    public WasmUserTagObject(
        JsObject prototype, WasmRealmState owner, WasmtimeTag native, ImmutableArray<WasmValueType> parameters)
        : base(prototype, owner, native, parameters)
    {
    }

    public WasmUserTagObject(
        JsObject prototype, ManagedWasmState owner, TagObj tag, ImmutableArray<WasmValueType> parameters)
        : base(prototype, owner, tag, parameters)
    {
    }
}

/// <summary><c>WebAssembly.JSTag</c>: the tag of a JavaScript value thrown through wasm.
/// Script cannot build an exception with it.</summary>
internal sealed class WasmJsTagObject : WasmTagObject
{
    public WasmJsTagObject(JsObject prototype, WasmRealmState owner, WasmtimeTag native)
        : base(prototype, owner, native, [WasmValueType.ExternRef])
    {
    }

    public WasmJsTagObject(JsObject prototype, ManagedWasmState owner, TagObj tag)
        : base(prototype, owner, tag, [WasmValueType.ExternRef])
    {
    }
}

internal sealed class WasmExceptionObject : JsObject
{
    private WasmExceptionNative _native;

    /// <summary>An exception from script or the managed runtime.</summary>
    public WasmExceptionObject(JsObject prototype, WasmUserTagObject tag, ImmutableArray<WasmPayloadValue> payload)
        : this(prototype, tag, payload, WasmExceptionNative.NotInWasm.Instance)
    {
    }

    /// <summary>An exception that left Wasmtime.</summary>
    public WasmExceptionObject(
        JsObject prototype, WasmUserTagObject tag, ImmutableArray<WasmPayloadValue> payload, WasmExnRoot native)
        : this(prototype, tag, payload, new WasmExceptionNative.InWasm(native))
    {
    }

    private WasmExceptionObject(
        JsObject prototype, WasmUserTagObject tag, ImmutableArray<WasmPayloadValue> payload, WasmExceptionNative native)
        : base(prototype)
    {
        Tag = tag;
        Payload = payload;
        _native = native;
    }

    public WasmUserTagObject Tag { get; }

    /// <summary>One value per tag parameter, already coerced to that parameter's type.</summary>
    public ImmutableArray<WasmPayloadValue> Payload { get; }

    public WasmExceptionNative Native => Volatile.Read(ref _native);

    /// <summary>The Wasmtime exception, made by <paramref name="allocate"/> the first time
    /// a script-made exception enters wasm.</summary>
    public WasmExnRoot EnterWasm(Func<WasmExnRoot> allocate)
    {
        if (Native is WasmExceptionNative.InWasm existing)
        {
            return existing.Root;
        }

        var entered = new WasmExceptionNative.InWasm(allocate());
        var previous = Interlocked.CompareExchange(ref _native, entered, WasmExceptionNative.NotInWasm.Instance);
        if (previous is WasmExceptionNative.InWasm winner)
        {
            entered.Root.Dispose();
            return winner.Root;
        }

        return entered.Root;
    }
}

/// <summary>Whether an Exception object has a Wasmtime exception.</summary>
internal abstract record WasmExceptionNative
{
    private WasmExceptionNative()
    {
    }

    /// <summary>No Wasmtime handle exists for the exception.</summary>
    public sealed record NotInWasm : WasmExceptionNative
    {
        public static readonly NotInWasm Instance = new();

        private NotInWasm()
        {
        }
    }

    /// <summary>The exception lives in the store and <see cref="Root"/> keeps it there.</summary>
    public sealed record InWasm(WasmExnRoot Root) : WasmExceptionNative;
}

/// <summary>A WebAssembly value held in an exception payload.</summary>
internal abstract record WasmPayloadValue
{
    private WasmPayloadValue()
    {
    }

    public abstract JsValue ToJsValue(JsRealm realm);

    public sealed record I32(int Value) : WasmPayloadValue
    {
        public override JsValue ToJsValue(JsRealm realm) => JsValue.Number(Value);
    }

    public sealed record I64(long Value) : WasmPayloadValue
    {
        public override JsValue ToJsValue(JsRealm realm) => JsValue.BigInt(new BigInteger(Value));
    }

    public sealed record F32(float Value) : WasmPayloadValue
    {
        public override JsValue ToJsValue(JsRealm realm) => JsValue.Number(Value);
    }

    public sealed record F64(double Value) : WasmPayloadValue
    {
        public override JsValue ToJsValue(JsRealm realm) => JsValue.Number(Value);
    }

    public sealed record ExternRef(JsValue Value) : WasmPayloadValue
    {
        public override JsValue ToJsValue(JsRealm realm) => Value;
    }

    /// <summary><see cref="Function"/> is null for a null reference.</summary>
    public sealed record FuncRef(JsObject? Function) : WasmPayloadValue
    {
        public override JsValue ToJsValue(JsRealm realm) => Function is null ? JsValue.Null : JsValue.Object(Function);
    }

    /// <summary>A value from wasm that has no script form in Starling: a v128, an exnref,
    /// or a non-null funcref. The runtime preserves the value on rethrow.</summary>
    public sealed record Opaque : WasmPayloadValue
    {
        public override JsValue ToJsValue(JsRealm realm) =>
            throw new JsThrow(realm.NewTypeError("The WebAssembly.Exception argument has a type that cannot cross into JavaScript"));
    }
}
