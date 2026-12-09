// SPDX-License-Identifier: Apache-2.0
using Starling.Wasm;

namespace Starling.Native;

/// <summary>A function that a plugin module exports. The plugin contract passes and returns <c>i32</c> values only.</summary>
internal readonly struct PluginExport(WasmFunction function)
{
    public void Call(params ReadOnlySpan<int> arguments) => function.Invoke(Convert(arguments));

    /// <summary>Calls a function that returns one <c>i32</c>.</summary>
    public int CallInt32(params ReadOnlySpan<int> arguments)
    {
        var results = function.Invoke(Convert(arguments));
        if (results.Length != 1)
        {
            throw new InvalidDataException($"The plugin function returned {results.Length} values, not one.");
        }

        return results[0].ToInt32();
    }

    private static WasmValue[] Convert(ReadOnlySpan<int> arguments)
    {
        var values = new WasmValue[arguments.Length];
        for (var i = 0; i < arguments.Length; i++)
        {
            values[i] = WasmValue.FromInt32(arguments[i]);
        }

        return values;
    }
}
