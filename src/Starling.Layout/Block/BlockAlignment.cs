// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Values;

namespace Starling.Layout.Block;

/// <summary>CSS Box Alignment 3 §5.1.1. The contents of a block container move together.</summary>
internal static class BlockAlignment
{
    // Also used by block_alignment.blood.
    [Flags]
    private enum Options
    {
        None = 0,
        Safe = 1,
        Unsafe = 2,
        Last = 4,
        CenterControl = 8,
    }

    internal static double Offset(CssValue alignment, double available, double used, bool centerControl = false)
    {
        if (available == used)
        {
            return 0;
        }

        var options = centerControl ? Options.CenterControl : Options.None;
        string position;
        if (alignment is CssKeyword keyword)
        {
            position = keyword.Name;
        }
        else if (alignment is CssValueList { Values: [CssKeyword prefix, CssKeyword value] })
        {
            position = value.Name;
            options |= prefix.Name switch
            {
                "safe" => Options.Safe,
                "unsafe" => Options.Unsafe,
                "last" => Options.Last,
                _ => Options.None,
            };
        }
        else
        {
            return 0;
        }

#if STARLING_BLOOD_ENGINE
        Span<double> sizes = [available, used];
        if (Starling.Codecs.BloodNative.BlockAlignment(position, (int)options, sizes) is { } valid)
        {
            return valid ? sizes[0] : 0;
        }
#endif
        var free = available - used;
        if (!double.IsFinite(free) || (free < 0 && (options & Options.Unsafe) == 0))
        {
            return 0;
        }
        return position switch
        {
            "center" => free / 2,
            "end" or "flow-end" or "flex-end" => free,
            "space-around" or "space-evenly" => Math.Max(0, free / 2),
            "baseline" when (options & Options.Last) != 0 => Math.Max(0, free),
            "normal" when centerControl => Math.Max(0, free / 2),
            _ => 0,
        };
    }
}
