// SPDX-License-Identifier: Apache-2.0
namespace Starling.Js.Runtime;

public sealed partial class JsVm
{
    /// <summary>The source path of the script or module whose code is running
    /// on this thread, or null outside script code. A native function uses it
    /// as the referrer when it resolves a module specifier.</summary>
    internal static string? CurrentScriptPath => t_current?.Chunk is { } chunk ? chunk.SourcePath ?? chunk.Name : null;

    /// <summary>Runs <paramref name="body"/> with <paramref name="vm"/> as this
    /// thread's active VM, so natives that take the running realm from
    /// <see cref="ActiveOnThread"/>, such as Proxy traps, use its realm.</summary>
    internal static JsValue RunAsActiveOnThread(JsVm vm, Func<JsVm, JsValue> body)
    {
        var previous = t_activeOnThread;
        t_activeOnThread = vm;
        try
        {
            return body(vm);
        }
        finally
        {
            t_activeOnThread = previous;
        }
    }
}
