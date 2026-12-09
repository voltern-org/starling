// SPDX-License-Identifier: Apache-2.0
namespace Starling.Wasm.Tests.Core20;

// Connect a fresh interpreter store here. Use an adapter to translate its
// failure types to WasmFailure. Let unexpected CLR exceptions fail the test.
public static class RuntimeAdapter
{
    public static IWasmStore CreateStore() => new StoreAdapter();
}

sealed class StoreAdapter : IWasmStore
{
    readonly WasmStore store = new();

    public void Dispose() => store.Dispose();

    public IWasmInstance Instantiate(ReadOnlyMemory<byte> binary)
    {
        try { return new InstanceAdapter(store.Instantiate(binary, WasmEdition.Core20)); }
        catch (WasmRuntimeException error) { throw Map(error); }
    }

    public void Register(string importName, IWasmInstance instance) =>
        store.Register(importName, ((InstanceAdapter)instance).Inner);

    internal static WasmFailure Map(WasmRuntimeException error) => error switch
    {
        MalformedException e => new(FailureKind.Malformed, detail: e.Message),
        InvalidException e => new(FailureKind.Invalid, detail: e.Message),
        UnlinkableException e => new(FailureKind.Unlinkable, detail: e.Message),
        ExhaustionException => new(FailureKind.Exhaustion),
        TrapException e when e.DuringInit => new(FailureKind.InstantiationTrap, MapTrap(e.Code), e.Message),
        TrapException e => new(FailureKind.Trap, MapTrap(e.Code), e.Message),
        _ => throw error,
    };

    static Trap MapTrap(TrapCode code) => code switch
    {
        TrapCode.Unreachable => Trap.Unreachable,
        TrapCode.MemoryBounds => Trap.MemoryBounds,
        TrapCode.DivideByZero => Trap.DivideByZero,
        TrapCode.IntegerOverflow => Trap.IntegerOverflow,
        TrapCode.InvalidConversion => Trap.InvalidConversion,
        TrapCode.TableBounds => Trap.TableBounds,
        TrapCode.UninitializedElement => Trap.UninitializedElement,
        TrapCode.IndirectCallTypeMismatch => Trap.IndirectCallTypeMismatch,
        _ => throw new ArgumentOutOfRangeException(nameof(code)),
    };
}

sealed class InstanceAdapter(WasmInstance inner) : IWasmInstance
{
    internal WasmInstance Inner { get; } = inner;

    public Value[] Invoke(string export, params Value[] arguments)
    {
        try
        {
            var results = Inner.Invoke(export, arguments.Select(ToWasm).ToArray());
            return results.Select(ToValue).ToArray();
        }
        catch (WasmRuntimeException error) { throw StoreAdapter.Map(error); }
    }

    public Value GetGlobal(string export)
    {
        try { return ToValue(Inner.GetGlobal(export)); }
        catch (WasmRuntimeException error) { throw StoreAdapter.Map(error); }
    }

    static WasmValue ToWasm(Value value) => value.Type switch
    {
        ValueTypeCode.I32 => new(ValType.I32, value.Bits & 0xFFFF_FFFF),
        ValueTypeCode.I64 => new(ValType.I64, value.Bits),
        ValueTypeCode.F32 => new(ValType.F32, value.Bits & 0xFFFF_FFFF),
        ValueTypeCode.F64 => new(ValType.F64, value.Bits),
        ValueTypeCode.V128 => new(ValType.V128, value.Bits, value.HighBits),
        ValueTypeCode.FuncRef => WasmValue.FromRef(ValType.FuncRef, value.IsNull ? null : value.Bits),
        ValueTypeCode.ExternRef => WasmValue.FromRef(ValType.ExternRef, value.IsNull ? null : value.Bits),
        _ => throw new ArgumentOutOfRangeException(nameof(value)),
    };

    static Value ToValue(WasmValue value) => value.Type switch
    {
        ValType.I32 => new(ValueTypeCode.I32, value.Bits & 0xFFFF_FFFF),
        ValType.I64 => new(ValueTypeCode.I64, value.Bits),
        ValType.F32 => new(ValueTypeCode.F32, value.Bits & 0xFFFF_FFFF),
        ValType.F64 => new(ValueTypeCode.F64, value.Bits),
        ValType.V128 => Value.V128(value.Bits, value.High),
        ValType.FuncRef => Value.FuncRef(value.Null ? null : value.Bits),
        ValType.ExternRef => Value.ExternRef(value.Null ? null : value.Bits),
        _ => throw new ArgumentOutOfRangeException(nameof(value)),
    };
}

public interface IWasmStore : IDisposable
{
    // Decode, validate, link and run the start function, in that order.
    IWasmInstance Instantiate(ReadOnlyMemory<byte> binary);
    void Register(string importName, IWasmInstance instance);
}

public interface IWasmInstance
{
    // Return results in signature order, or an empty array for a void function.
    Value[] Invoke(string export, params Value[] arguments);
    Value GetGlobal(string export);
}

public enum ValueTypeCode { I32, I64, F32, F64, V128, FuncRef, ExternRef }
public readonly record struct Value(ValueTypeCode Type, ulong Bits, ulong HighBits = 0, bool IsNull = false)
{
    public static Value I32(int value) => new(ValueTypeCode.I32, unchecked((uint)value));
    public static Value I64(long value) => new(ValueTypeCode.I64, unchecked((ulong)value));
    public static Value F32(float value) => new(ValueTypeCode.F32, BitConverter.SingleToUInt32Bits(value));
    public static Value F64(double value) => new(ValueTypeCode.F64, BitConverter.DoubleToUInt64Bits(value));
    // Lane zero occupies the least significant bits of low.
    public static Value V128(ulong low, ulong high) => new(ValueTypeCode.V128, low, high);
    // Stable IDs identify references within a store. Zero is a valid ID.
    public static Value ExternRef(ulong? id) => new(ValueTypeCode.ExternRef, id ?? 0, IsNull: id is null);
    public static Value FuncRef(ulong? id) => new(ValueTypeCode.FuncRef, id ?? 0, IsNull: id is null);
    public override string ToString() => Type switch
    {
        ValueTypeCode.V128 => $"V128 0x{HighBits:X16}{Bits:X16}",
        ValueTypeCode.FuncRef or ValueTypeCode.ExternRef => IsNull ? $"{Type} null" : $"{Type} #{Bits}",
        _ => $"{Type} 0x{Bits:X}"
    };
}

public enum FailureKind { Malformed, Invalid, Unlinkable, InstantiationTrap, Trap, Exhaustion }
public enum Trap
{
    Unreachable, MemoryBounds, DivideByZero, IntegerOverflow, InvalidConversion,
    TableBounds, UninitializedElement, IndirectCallTypeMismatch
}

// Every failure carries its kind, so the standard constructor set does not apply.
#pragma warning disable RCS1194
public sealed class WasmFailure(FailureKind kind, Trap? trap = null, string? detail = null)
    : Exception(detail ?? $"{kind} {trap}")
{
    public FailureKind Kind { get; } = kind;
    public Trap? Reason { get; } = trap;
}
#pragma warning restore RCS1194
