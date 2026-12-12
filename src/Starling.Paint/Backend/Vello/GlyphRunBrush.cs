// SPDX-License-Identifier: Apache-2.0
namespace Starling.Paint.Vello;

internal static class GlyphRunBrush
{
    private static readonly float[] Contrast = CreateContrastTable();

    internal static void Apply(Span<Rgba32> destination, ReadOnlySpan<byte> source, ReadOnlySpan<byte> clip, Rgba32 color)
    {
        if (clip.IsEmpty)
        {
            for (var i = 0; i < source.Length; i++)
            {
                if (source[i] != 0)
                {
                    PixelBlend.Over(ref destination[i], color, Contrast[source[i]]);
                }
            }

            return;
        }

        for (var i = 0; i < source.Length; i++)
        {
            if (source[i] != 0 && clip[i] != 0)
            {
                PixelBlend.Over(ref destination[i], color, Contrast[source[i]] * (clip[i] / 255f));
            }
        }
    }

    private static float[] CreateContrastTable()
    {
        var table = new float[256];
        for (var i = 0; i < table.Length; i++)
        {
            var c = i / 255f;
            table[i] = c + (0.5f * c * (1f - c) * ((2f * c) - 1f));
        }

        return table;
    }
}
