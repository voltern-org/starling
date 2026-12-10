// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;

namespace Starling.Js.Jit;

/// <summary>Which tiers a <see cref="Runtime.JsVm"/> uses to run hot loops.</summary>
internal enum JitMode
{
    /// <summary>Interpreter only. Always the mode where the runtime cannot
    /// compile dynamic code, such as NativeAOT.</summary>
    Off = 0,

    /// <summary>Compile a loop once its back-edge has run
    /// <see cref="JitTier.DefaultThreshold"/> times.</summary>
    Tiered,

    /// <summary>Compile a loop at its first back-edge.</summary>
    Eager,
}

/// <summary>Process-wide baseline JIT settings. <c>STARLING_JS_JIT</c> is read
/// once: unset selects <see cref="JitMode.Tiered"/>, <c>off</c> selects
/// <see cref="JitMode.Off"/> and <c>eager</c> selects <see cref="JitMode.Eager"/>.</summary>
internal static class JitTier
{
    /// <summary>Back-edges a loop runs in the interpreter before it compiles.</summary>
    public const int DefaultThreshold = 1000;

    /// <summary>Calls a function runs before its chunk compiles as a whole.</summary>
    public const int FunctionThreshold = 500;

    public static JitMode DefaultMode { get; } = ReadMode(Environment.GetEnvironmentVariable("STARLING_JS_JIT"));

    /// <summary>True where System.Reflection.Emit code runs compiled. The
    /// <see cref="RuntimeFeature.IsDynamicCodeSupported"/> check is also the
    /// guard the NativeAOT compiler recognizes to drop the emitter.</summary>
    public static bool CanCompile => RuntimeFeature.IsDynamicCodeSupported && RuntimeFeature.IsDynamicCodeCompiled;

    private static JitMode ReadMode(string? setting)
    {
        if (!CanCompile || string.Equals(setting, "off", StringComparison.OrdinalIgnoreCase))
        {
            return JitMode.Off;
        }

        return string.Equals(setting, "eager", StringComparison.OrdinalIgnoreCase) ? JitMode.Eager : JitMode.Tiered;
    }
}
