// SPDX-License-Identifier: Apache-2.0
using System.Runtime.InteropServices;

namespace Starling.Paint.Vello;

// Matches Op in glyphs.rs. Values 0 through 4 belong to VectorPath.
internal enum GlyphOp
{
    Transform = 5,
    Restore,
    ClipGlyph,
    ClipBox,
    PopClip,
    PushLayer,
    PopLayer,
    Solid,
    Linear,
    Radial,
    Sweep,
    Png,
}

internal static partial class VelloNative
{
    [LibraryImport("starling_vello", EntryPoint = "starling_glyph")]
    private static partial nint Glyph(ReadOnlySpan<byte> data, nuint length, ReadOnlySpan<ShapeAxis> axes,
        nuint axisCount, ushort glyphId, float size, out nuint commandCount);

    internal static double[] GlyphCommands(Font font, ushort glyphId)
    {
        var axes = font.Variations.Count == 0 ? [] : new ShapeAxis[font.Variations.Count];
        var count = 0;
        if (axes.Length != 0)
        {
            foreach (var (tag, value) in font.Variations)
            {
                if (tag.Length == 4)
                {
                    var key = ((uint)tag[0] << 24) | ((uint)tag[1] << 16) | ((uint)tag[2] << 8) | tag[3];
                    axes[count++] = new ShapeAxis(key, value);
                }
            }
        }

        var data = Glyph(font.Data, (nuint)font.Data.Length, axes, (nuint)count, glyphId, font.Size, out var length);
        if (data == 0)
        {
            return [];
        }

        try
        {
            var commands = new double[checked((int)length)];
            Marshal.Copy(data, commands, 0, commands.Length);
            return commands;
        }
        finally
        {
            PathFree(data, length);
        }
    }
}
