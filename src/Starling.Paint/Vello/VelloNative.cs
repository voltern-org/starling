// SPDX-License-Identifier: Apache-2.0
using System.Runtime.InteropServices;

namespace Starling.Paint.Vello;

internal static partial class VelloNative
{
    [LibraryImport("starling_vello", EntryPoint = "starling_fill")]
    internal static partial int Fill(ReadOnlySpan<double> commands, nuint count, ReadOnlySpan<double> matrix,
        byte evenOdd, nuint width, nuint height, Span<byte> output, nuint length);

    [LibraryImport("starling_vello", EntryPoint = "starling_path_bounds")]
    internal static partial void PathBounds(ReadOnlySpan<double> commands, nuint count, Span<double> bounds);

    [LibraryImport("starling_vello", EntryPoint = "starling_path_flatten")]
    internal static partial nint PathFlatten(ReadOnlySpan<double> commands, nuint count, out nuint length);

    [LibraryImport("starling_vello", EntryPoint = "starling_path_stroke")]
    internal static partial nint PathStroke(ReadOnlySpan<double> commands, nuint count, double width, LineCap cap, LineJoin join,
        double miterLimit, ReadOnlySpan<float> pattern, nuint patternLength, double offset, out nuint length);

    [LibraryImport("starling_vello", EntryPoint = "starling_path_free")]
    internal static partial void PathFree(nint data, nuint length);
}
