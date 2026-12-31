// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Properties;
using Starling.Css.Values;
using Starling.Layout.Scroll;

namespace Starling.Layout.Box;

/// <summary>Maps a single input line from shaping coordinates to the control's
/// content box. The same map positions its glyphs, caret, hit targets and value ranges.</summary>
internal readonly record struct InputTextGeometry(
    Matrix2D Transform, ScrollRange Range, double Width, double Height, double RunLeft, double RunTop)
{
    public static InputTextGeometry For(Box box, TextControlLayout layout)
    {
        var (left, top) = layout.RunOrigin(box);
        var width = Math.Max(0, box.Frame.Width - box.Border.Horizontal - box.Padding.Horizontal);
        var height = Math.Max(0, box.Frame.Height - box.Border.Vertical - box.Padding.Vertical);
        var line = layout.Lines.Lines[0];
        var advance = layout.ShowsPlaceholder && layout.Text.Fragments.Count != 0
            ? layout.Text.Fragments[0].Width : line.XOf(line.End);
        var vertical = box.VerticalInput;
        var rtl = box.Style?.Get(PropertyId.Direction) is CssKeyword { Name: "rtl" };
        var ccw = box.Style?.Get(PropertyId.WritingMode) is CssKeyword { Name: "sideways-lr" };
        var align = (box.Style?.Get(PropertyId.TextAlignLast) as CssKeyword)?.Name;
        if (align is null or "auto")
        {
            align = (box.Style?.Get(PropertyId.TextAlignAll) as CssKeyword)?.Name;
        }
        var alignment = align switch
        {
            "left" or "-webkit-left" => 0,
            "center" or "-webkit-center" => 1,
            "right" or "-webkit-right" => 2,
            "end" => rtl ? 0 : 2,
            _ => rtl ? 2 : 0,
        };

#if STARLING_BLOOD_ENGINE
        var flags = (vertical ? 1 : 0) | (rtl ? 2 : 0) | (ccw ? 4 : 0) | (alignment << 3);
        Span<double> v = stackalloc double[] { width, height, line.Top, line.Height, advance, left, top, 0 };
        if (Starling.Codecs.BloodNative.TryHtmlInputGeometry(v, flags))
        {
            return new(new(v[0], v[1], v[2], v[3], v[4], v[5]),
                layout.ShowsPlaceholder ? ScrollRange.None : ScrollRange.Of(v[6], v[7]), width, height, left, top);
        }
#endif
        var remaining = (vertical ? height : width) - advance;
        var shift = remaining < 0 ? (rtl ? remaining : 0) : remaining * (alignment / 2d);
        var range = layout.ShowsPlaceholder || remaining >= 0 ? ScrollRange.None
            : rtl != ccw ? ScrollRange.Of(remaining, 0) : ScrollRange.Of(0, -remaining);
        var center = line.Top + line.Height / 2;
        var transform = !vertical ? Matrix2D.Translate(shift, 0)
            : ccw ? new Matrix2D(0, -1, 1, 0, width / 2 - left - center, height - top - shift)
            : new Matrix2D(0, 1, -1, 0, width / 2 - left + center, shift - top);
        return new(transform, range, width, height, left, top);
    }

    // This map only translates and turns by a quarter, so transposing the
    // two basis vectors undoes its rotation.
    public (double X, double Y) ToLogical(double x, double y)
    {
        x -= Transform.E;
        y -= Transform.F;
        return (Transform.A * x + Transform.B * y, Transform.C * x + Transform.D * y);
    }

    public Rect ToPhysical(Rect rect)
    {
        var (x1, y1) = Transform.Transform(rect.X, rect.Y);
        var (x2, y2) = Transform.Transform(rect.Right, rect.Bottom);
        return new Rect(Math.Min(x1, x2), Math.Min(y1, y2), Math.Abs(x2 - x1), Math.Abs(y2 - y1));
    }
}
