// SPDX-License-Identifier: Apache-2.0
using System.Runtime.InteropServices;

namespace Starling.Paint.Vello;

internal static partial class VelloNative
{
    [LibraryImport("starling_vello", EntryPoint = "starling_font_files")]
    internal static partial nint FontFiles(out nuint length);

    [LibraryImport("starling_vello", EntryPoint = "starling_font_metrics")]
    internal static partial byte FontMetrics(ReadOnlySpan<byte> data, nuint length, ReadOnlySpan<float> values,
        nuint count, Span<float> metrics);

    [LibraryImport("starling_vello", EntryPoint = "starling_font_glyph")]
    internal static partial uint FontGlyph(ReadOnlySpan<byte> data, nuint length, int codePoint);
}
