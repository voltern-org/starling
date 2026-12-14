// SPDX-License-Identifier: Apache-2.0

using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Starling.Js.Runtime;
using Starling.Wasm;

namespace Starling.Bindings;

internal sealed partial class ManagedWasmState
{
    private readonly ConditionalWeakTable<TagObj, WasmTagObject> _tags = new();
    private WasmJsTagObject? _jsTag;

    // A rethrow in either direction preserves the exception and any opaque fields.
    private readonly ConditionalWeakTable<ExnObj, WasmExceptionObject> _scriptExceptions = new();
    private readonly ConditionalWeakTable<WasmExceptionObject, ExnObj> _guestExceptions = new();

    public WasmJsTagObject JsTag
    {
        get
        {
            if (_jsTag is null)
            {
                var tag = NewTag([WasmValueType.ExternRef]);
                _jsTag = new WasmJsTagObject(TagPrototype, this, tag);
                _tags.Add(tag, _jsTag);
            }

            return _jsTag;
        }
    }

    public WasmUserTagObject CreateTag(JsObject prototype, ImmutableArray<WasmValueType> parameters)
    {
        var tag = NewTag(parameters);
        var wrapper = new WasmUserTagObject(prototype, this, tag, parameters);
        _tags.Add(tag, wrapper);
        return wrapper;
    }

    private static VTy ManagedType(WasmValueType type) => type switch
    {
        WasmValueType.I32 => StackType.I32,
        WasmValueType.I64 => StackType.I64,
        WasmValueType.F32 => StackType.F32,
        WasmValueType.F64 => StackType.F64,
        WasmValueType.V128 => StackType.V128,
        WasmValueType.ExternRef => StackType.ExternRef,
        WasmValueType.FuncRef => StackType.FuncRef,
        _ => throw new InvalidOperationException("Unsupported WebAssembly value type."),
    };

    private static WasmValueType ScriptType(VTy type) => type.Kind switch
    {
        StackType.I32 => WasmValueType.I32,
        StackType.I64 => WasmValueType.I64,
        StackType.F32 => WasmValueType.F32,
        StackType.F64 => WasmValueType.F64,
        StackType.V128 => WasmValueType.V128,
        _ => WasmTypes.AsRef(type) switch
        {
            { Heap: HeapKind.Extern, Nullable: true } => WasmValueType.ExternRef,
            { Heap: HeapKind.Func, Nullable: true } => WasmValueType.FuncRef,
            _ => WasmValueType.Other,
        },
    };

    private static TagObj NewTag(ImmutableArray<WasmValueType> parameters)
    {
        var types = new VTy[parameters.Length];
        for (var i = 0; i < types.Length; i++)
        {
            types[i] = ManagedType(parameters[i]);
        }

        var type = new FuncType { Params = types };
        return new TagObj { Type = type, Types = [new CompType { Kind = CompKind.Func, Func = type }] };
    }

    internal TagObj ImportTag(WasmTagObject tag) =>
        tag.ManagedOwner == this && tag.ManagedTag is { } value
            ? value
            : throw new UnlinkableException("WebAssembly tag belongs to a different store");

    internal WasmTagObject ExportTag(TagObj tag)
    {
        if (_tags.TryGetValue(tag, out var existing))
        {
            return existing;
        }

        var parameters = ImmutableArray.CreateBuilder<WasmValueType>(tag.Type.Params.Length);
        foreach (var type in tag.Type.Params)
        {
            parameters.Add(ScriptType(type));
        }

        var wrapper = new WasmUserTagObject(TagPrototype, this, tag, parameters.MoveToImmutable());
        _tags.Add(tag, wrapper);
        return wrapper;
    }

    private ExnObj ToException(JsValue value)
    {
        if (!value.IsObject || value.AsObject is not WasmExceptionObject exception || exception.Tag.ManagedOwner != this)
        {
            return new ExnObj(ImportTag(JsTag), [ToExternRef(value)]);
        }

        if (_guestExceptions.TryGetValue(exception, out var existing))
        {
            return existing;
        }

        var args = new Slot[exception.Payload.Length];
        for (var i = 0; i < args.Length; i++)
        {
            args[i] = exception.Payload[i] switch
            {
                WasmPayloadValue.I32 item => new Slot(unchecked((uint)item.Value)),
                WasmPayloadValue.I64 item => new Slot(unchecked((ulong)item.Value)),
                WasmPayloadValue.F32 item => new Slot(BitConverter.SingleToUInt32Bits(item.Value)),
                WasmPayloadValue.F64 item => new Slot(BitConverter.DoubleToUInt64Bits(item.Value)),
                WasmPayloadValue.ExternRef item => ToExternRef(item.Value),
                WasmPayloadValue.FuncRef { Function: null } => new Slot { NullHeap = HeapKind.NoFunc },
                WasmPayloadValue.FuncRef => throw new JsThrow(Realm.NewTypeError(
                    "Starling cannot pass a WebAssembly.Exception with a function payload into WebAssembly")),
                _ => throw new InvalidOperationException("Unsupported WebAssembly exception argument."),
            };
        }

        var guest = new ExnObj(ImportTag(exception.Tag), args);
        _guestExceptions.Add(exception, guest);
        _scriptExceptions.Add(guest, exception);
        return guest;
    }

    internal JsValue Uncaught(ExnObj exception)
    {
        if (_scriptExceptions.TryGetValue(exception, out var existing))
        {
            return JsValue.Object(existing);
        }

        var tag = ExportTag(exception.Tag);
        if (tag is WasmJsTagObject)
        {
            return FromExternRef(exception.Args[0]).ToJsValue(Realm);
        }

        var payload = ImmutableArray.CreateBuilder<WasmPayloadValue>(exception.Args.Length);
        for (var i = 0; i < exception.Args.Length; i++)
        {
            var slot = exception.Args[i];
            payload.Add(tag.Parameters[i] switch
            {
                WasmValueType.I32 => new WasmPayloadValue.I32(unchecked((int)slot.Lo)),
                WasmValueType.I64 => new WasmPayloadValue.I64(unchecked((long)slot.Lo)),
                WasmValueType.F32 => new WasmPayloadValue.F32(BitConverter.UInt32BitsToSingle((uint)slot.Lo)),
                WasmValueType.F64 => new WasmPayloadValue.F64(BitConverter.UInt64BitsToDouble(slot.Lo)),
                WasmValueType.ExternRef => FromExternRef(slot),
                WasmValueType.FuncRef when slot.Ref is null => new WasmPayloadValue.FuncRef(null),
                _ => new WasmPayloadValue.Opaque(),
            });
        }

        var wrapper = new WasmExceptionObject(ExceptionPrototype, (WasmUserTagObject)tag, payload.MoveToImmutable());
        _guestExceptions.Add(wrapper, exception);
        _scriptExceptions.Add(exception, wrapper);
        return JsValue.Object(wrapper);
    }

    private static Slot ToExternRef(JsValue value) =>
        value.IsNull ? new Slot { NullHeap = HeapKind.NoExtern } : new Slot { Ref = value };

    private static WasmPayloadValue FromExternRef(Slot slot) => slot.Ref switch
    {
        null => new WasmPayloadValue.ExternRef(JsValue.Null),
        JsValue value => new WasmPayloadValue.ExternRef(value),
        ExternWrap { Inner: JsValue value } => new WasmPayloadValue.ExternRef(value),
        _ => new WasmPayloadValue.Opaque(),
    };
}
