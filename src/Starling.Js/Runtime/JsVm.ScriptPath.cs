// SPDX-License-Identifier: Apache-2.0
namespace Starling.Js.Runtime;

public sealed partial class JsVm
{
    /// <summary>The source path of the script or module whose code is running
    /// on this thread, or null outside script code. A native function uses it
    /// as the referrer when it resolves a module specifier.</summary>
    internal static string? CurrentScriptPath => t_current?.Chunk is { } chunk ? chunk.SourcePath ?? chunk.Name : null;
}
