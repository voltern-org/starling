// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Cascade;
using Starling.Css.Properties;
using Starling.Css.Values;

namespace Starling.Layout.Compositor;

/// <summary>The box <c>overflow-clip-margin</c> outsets: CSS Overflow 4 §3.2.</summary>
public enum OverflowClipBox
{
    PaddingBox = 0,
    ContentBox,
    BorderBox,
}

/// <summary>
/// The clip edge of a box whose overflow is <c>clip</c> on one or both axes
/// and neither scrolls nor hides: CSS Overflow 4 §3.2, the
/// <c>overflow-clip-margin</c> reference box outset by its length. An axis
/// that does not clip is unbounded, with infinite edges.
/// </summary>
public readonly record struct OverflowClipEdge(double Left, double Top, double Right, double Bottom, OverflowClipBox Reference, double Margin)
{
    /// <summary>A finite stand-in for an unbounded edge, for rectangle arithmetic.</summary>
    public const double Unbounded = 1e7;

    public bool ClipsX => double.IsFinite(Left);

    public bool ClipsY => double.IsFinite(Top);

    /// <summary>The edge as a rectangle, with an unbounded axis spanning <see cref="Unbounded"/> around the box.</summary>
    public Rect ToRect()
    {
        var left = ClipsX ? Left : -Unbounded;
        var right = ClipsX ? Right : Unbounded;
        var top = ClipsY ? Top : -Unbounded;
        var bottom = ClipsY ? Bottom : Unbounded;
        return new Rect(left, top, Math.Max(0, right - left), Math.Max(0, bottom - top));
    }

    /// <summary>
    /// The clip edge of <paramref name="box"/>, whose border box is at
    /// (<paramref name="frameX"/>, <paramref name="frameY"/>); null when no
    /// axis is <c>clip</c>. CSS Overflow 3 §3.1: beside an axis that scrolls
    /// or hides, <c>clip</c> computes to <c>hidden</c>, so the box clips at
    /// its border box as other clipping overflow does, and this is null too.
    /// </summary>
    public static OverflowClipEdge? Of(Box.Box box, ComputedStyle style, double frameX, double frameY)
    {
        ArgumentNullException.ThrowIfNull(box);
        ArgumentNullException.ThrowIfNull(style);
        var x = style.Get(PropertyId.OverflowX) as CssKeyword;
        var y = style.Get(PropertyId.OverflowY) as CssKeyword;
        var containsPaint = box.HasPaintContainment(style);
        var clipX = x is { Name: "clip" } || (containsPaint && x is null or { Name: "visible" });
        var clipY = y is { Name: "clip" } || (containsPaint && y is null or { Name: "visible" });
        if ((!clipX && !clipY) || x is not (null or { Name: "clip" or "visible" }) || y is not (null or { Name: "clip" or "visible" }))
        {
            return null;
        }

        var (reference, margin) = ClipMargin(style.Get(PropertyId.OverflowClipMargin));
        double left = frameX, top = frameY, right = frameX + box.Frame.Width, bottom = frameY + box.Frame.Height;
        if (reference is not OverflowClipBox.BorderBox)
        {
            left += box.Border.Left;
            top += box.Border.Top;
            right -= box.Border.Right;
            bottom -= box.Border.Bottom;
        }

        if (reference is OverflowClipBox.ContentBox)
        {
            left += box.Padding.Left;
            top += box.Padding.Top;
            right -= box.Padding.Right;
            bottom -= box.Padding.Bottom;
        }

        return new OverflowClipEdge(
            clipX ? left - margin : double.NegativeInfinity,
            clipY ? top - margin : double.NegativeInfinity,
            clipX ? right + margin : double.PositiveInfinity,
            clipY ? bottom + margin : double.PositiveInfinity,
            reference,
            margin);
    }

    private static (OverflowClipBox Reference, double Margin) ClipMargin(CssValue? value) => value switch
    {
        CssLength { Unit: CssLengthUnit.Px } length => (OverflowClipBox.PaddingBox, Math.Max(0, length.Value)),
        CssKeyword { Name: var name } => (ReferenceBox(name), 0),
        CssValueList list => (
            ReferenceBox(list.Values.OfType<CssKeyword>().FirstOrDefault()?.Name),
            Math.Max(0, list.Values.OfType<CssLength>().FirstOrDefault(l => l.Unit == CssLengthUnit.Px)?.Value ?? 0)),
        _ => (OverflowClipBox.PaddingBox, 0),
    };

    private static OverflowClipBox ReferenceBox(string? name) => name switch
    {
        "content-box" => OverflowClipBox.ContentBox,
        "border-box" => OverflowClipBox.BorderBox,
        _ => OverflowClipBox.PaddingBox,
    };
}
