// SPDX-License-Identifier: Apache-2.0
namespace Starling.Wasm;

/// <summary>
/// The body of a function that a module imports from the host. It sets every element of
/// <paramref name="results"/> to a value of the declared result type. The first argument is the
/// instance whose code made the call.
/// </summary>
/// <remarks>An exception it throws ends the call into the module. The module cannot catch it.</remarks>
public delegate void WasmHostCallback(WasmInstance caller, ReadOnlySpan<WasmValue> arguments, Span<WasmValue> results);

/// <summary>A host function with its export name and type, for <see cref="WasmStore.RegisterHost"/>.</summary>
public sealed class WasmHostFunction
{
    /// <summary>Declares a host function. Its values can be <c>i32</c>, <c>i64</c>, <c>f32</c> and <c>f64</c> only.</summary>
    /// <exception cref="ArgumentException">A parameter or result has another type.</exception>
    public WasmHostFunction(
        string name, ReadOnlySpan<ValType> parameters, ReadOnlySpan<ValType> results, WasmHostCallback callback)
    {
        Name = name;
        Type = new FuncType { Params = Numeric(parameters, nameof(parameters)), Results = Numeric(results, nameof(results)) };
        Callback = callback;
    }

    internal string Name { get; }

    internal FuncType Type { get; }

    internal WasmHostCallback Callback { get; }

    private static VTy[] Numeric(ReadOnlySpan<ValType> types, string parameter)
    {
        var converted = new VTy[types.Length];
        for (int i = 0; i < types.Length; i++)
        {
            converted[i] = types[i] switch
            {
                ValType.I32 => StackType.I32,
                ValType.I64 => StackType.I64,
                ValType.F32 => StackType.F32,
                ValType.F64 => StackType.F64,
                var other => throw new ArgumentException($"A host function cannot take or return {other}.", parameter),
            };
        }

        return converted;
    }
}

/// <summary>A function that an instance exports.</summary>
public sealed class WasmFunction
{
    private readonly WasmInstance _instance;
    private readonly FuncObj _function;

    internal WasmFunction(WasmInstance instance, FuncObj function)
    {
        _instance = instance;
        _function = function;
    }

    /// <summary>Calls the function and returns its results in declaration order.</summary>
    /// <exception cref="InvalidOperationException">The arguments do not match the function's parameter types.</exception>
    /// <exception cref="WasmRuntimeException">The module trapped, exhausted the call stack or left an exception uncaught.</exception>
    public WasmValue[] Invoke(params ReadOnlySpan<WasmValue> arguments) => _instance.Invoke(_function, arguments);
}

/// <summary>A linear memory that an instance exports.</summary>
public sealed class WasmMemory
{
    private readonly MemoryInst _memory;

    internal WasmMemory(MemoryInst memory) => _memory = memory;

    /// <summary>
    /// The bytes from <paramref name="address"/> for <paramref name="length"/>. A call into the module can
    /// grow the memory and move it, so use the span only until the next call.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The range is not inside the memory.</exception>
    public Span<byte> GetSpan(long address, int length)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(address);
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        var data = _memory.Data;
        if (address > data.Length - length)
        {
            throw new ArgumentOutOfRangeException(
                nameof(address), $"Bytes {address} to {address + length} are outside a memory of {data.Length} bytes.");
        }

        return data.AsSpan((int)address, length);
    }
}
