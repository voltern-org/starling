// SPDX-License-Identifier: Apache-2.0
namespace Starling.Wasm.Tests.Core10;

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
        try { return new InstanceAdapter(store.Instantiate(binary)); }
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

    public Value? Invoke(string export, params Value[] arguments)
    {
        try
        {
            var result = Inner.Invoke(export, arguments.Select(ToWasm).ToArray());
            return result.Length == 0 ? null : ToValue(result[0]);
        }
        catch (WasmRuntimeException error) { throw StoreAdapter.Map(error); }
    }

    public Value GetGlobal(string export)
    {
        try { return ToValue(Inner.GetGlobal(export)); }
        catch (WasmRuntimeException error) { throw StoreAdapter.Map(error); }
    }

    static WasmValue ToWasm(Value value) => new(value.Type switch
    {
        ValueTypeCode.I32 => ValType.I32,
        ValueTypeCode.I64 => ValType.I64,
        ValueTypeCode.F32 => ValType.F32,
        ValueTypeCode.F64 => ValType.F64,
        _ => throw new ArgumentOutOfRangeException(nameof(value)),
    }, value.Bits);

    static Value ToValue(WasmValue value) => new(value.Type switch
    {
        ValType.I32 => ValueTypeCode.I32,
        ValType.I64 => ValueTypeCode.I64,
        ValType.F32 => ValueTypeCode.F32,
        ValType.F64 => ValueTypeCode.F64,
        _ => throw new ArgumentOutOfRangeException(nameof(value)),
    }, value.Type is ValType.I32 or ValType.F32 ? value.Bits & 0xFFFF_FFFF : value.Bits);
}

public interface IWasmStore : IDisposable
{
    // Decode, validate, link and run the start function, in that order.
    IWasmInstance Instantiate(ReadOnlyMemory<byte> binary);
    void Register(string importName, IWasmInstance instance);
}

public interface IWasmInstance
{
    // A void function returns null. Core 1.0 permits at most one result.
    Value? Invoke(string export, params Value[] arguments);
    Value GetGlobal(string export);
}

public enum ValueTypeCode { I32, I64, F32, F64 }
public readonly record struct Value(ValueTypeCode Type, ulong Bits)
{
    public static Value I32(int value) => new(ValueTypeCode.I32, unchecked((uint)value));
    public static Value I64(long value) => new(ValueTypeCode.I64, unchecked((ulong)value));
    public static Value F32(float value) => new(ValueTypeCode.F32, BitConverter.SingleToUInt32Bits(value));
    public static Value F64(double value) => new(ValueTypeCode.F64, BitConverter.DoubleToUInt64Bits(value));
    public override string ToString() => $"{Type} 0x{Bits:X}";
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
