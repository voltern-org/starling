// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Cascade;
using Starling.Css.Properties;
using Starling.Css.Transforms;
using Starling.Css.Values;

namespace Starling.Layout.Compositor;

/// <summary>
/// The transform a box paints and hit-tests through: CSS Transforms 2
/// "current transformation matrix" with the parent's <c>perspective</c>.
/// Painting, hit testing and geometry queries all read this one matrix.
/// </summary>
public static class BoxTransform
{
    /// <summary>
    /// The effective matrix of <paramref name="box"/> in its own coordinates,
    /// whose origin is the top-left of its border box: the parent's
    /// perspective, then <c>T(origin) × translate × rotate × scale ×
    /// transform × T(-origin)</c>. Null when nothing transforms the box: no
    /// transform property is set, the box has no area, or the product is the identity.
    /// </summary>
    public static TransformMatrix? TryGetLocalMatrix(Box.Box box, TransformInputs inputs)
    {
        ArgumentNullException.ThrowIfNull(box);
        ArgumentNullException.ThrowIfNull(inputs);
        if (box.Frame.Width <= 0 && box.Frame.Height <= 0)
        {
            return null;
        }

        if (inputs.StyleOf(box) is not { } style || !IsTransformable(box, style))
        {
            return null;
        }

        TransformMatrix? own = HasTransformProperty(style) ? OwnMatrix(box, style) : null;
        var preserves = UsesPreserveThreeD(style);
        if ((own is not { IsIdentity: false }) && !preserves)
        {
            return null;
        }

        var matrix = own ?? TransformMatrix.Identity;
        if (ParentPerspective(box, inputs) is { } perspective)
        {
            matrix = perspective.Multiply(matrix);
        }

        return matrix.IsIdentity ? null : matrix;
    }

    /// <summary>
    /// <see cref="TryGetLocalMatrix"/> in the coordinates of the box's
    /// parent space, for a box whose border box starts at
    /// (<paramref name="frameX"/>, <paramref name="frameY"/>).
    /// </summary>
    public static TransformMatrix? TryGetMatrix(Box.Box box, TransformInputs inputs, double frameX, double frameY)
        => TryGetLocalMatrix(box, inputs) is { } local ? local.About(frameX, frameY) : null;

    /// <summary>
    /// True when any of <c>transform</c>, <c>translate</c>, <c>rotate</c> or
    /// <c>scale</c> holds a value other than <c>none</c>.
    /// </summary>
    public static bool HasTransformProperty(ComputedStyle style)
    {
        ArgumentNullException.ThrowIfNull(style);
        return TransformParser.AsList(style.Get(PropertyId.Transform)) is not null
            || TransformParser.AsTranslate(style.Get(PropertyId.Translate)) is not null
            || TransformParser.AsRotate(style.Get(PropertyId.Rotate)) is not null
            || TransformParser.AsScale(style.Get(PropertyId.Scale)) is not null;
    }

    /// <summary>
    /// CSS Transforms 1 §3 transformable element: every box but a non-atomic
    /// inline box, so a <c>display: inline</c> box ignores the transform
    /// properties while an inline-block takes them.
    /// </summary>
    public static bool IsTransformable(Box.Box box, ComputedStyle style)
    {
        ArgumentNullException.ThrowIfNull(box);
        ArgumentNullException.ThrowIfNull(style);
        return box.Kind switch
        {
            Box.BoxKind.Text or Box.BoxKind.AnonymousBlock => false,
            Box.BoxKind.Inline => style.Get(PropertyId.Display) is not CssKeyword { Name: "inline" },
            _ => true,
        };
    }

    /// <summary>True when <c>backface-visibility: hidden</c> applies to the box.</summary>
    public static bool HidesBackface(ComputedStyle style)
    {
        ArgumentNullException.ThrowIfNull(style);
        return style.Get(PropertyId.BackfaceVisibility) is CssKeyword { Name: var name }
            && name.Equals("hidden", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// True when the box has <c>backface-visibility: hidden</c> and its
    /// accumulated 3D matrix turns its back to the viewer. The matrix
    /// accumulates through ancestors with <c>transform-style: preserve-3d</c>.
    /// </summary>
    public static bool IsBackFaceHidden(Box.Box box, TransformInputs inputs)
    {
        ArgumentNullException.ThrowIfNull(box);
        ArgumentNullException.ThrowIfNull(inputs);
        if (inputs.StyleOf(box) is not { } style || !HidesBackface(style) || !IsTransformable(box, style))
        {
            return false;
        }

        var accumulated = TryGetLocalMatrix(box, inputs) ?? TransformMatrix.Identity;
        var current = box;
        while (ElementParent(current, out var offsetX, out var offsetY) is { } parent
            && inputs.StyleOf(parent) is { } parentStyle && IsTransformable(parent, parentStyle) && UsesPreserveThreeD(parentStyle))
        {
            accumulated = TransformMatrix.Translate(offsetX, offsetY, 0).Multiply(accumulated);
            if (TryGetLocalMatrix(parent, inputs) is { } parentMatrix)
            {
                accumulated = parentMatrix.Multiply(accumulated);
            }

            current = parent;
        }

        return accumulated.IsBackFaceShowing;
    }

    /// <summary>True when <c>transform-style: preserve-3d</c> applies to the box.</summary>
    public static bool PreservesThreeD(ComputedStyle style)
    {
        ArgumentNullException.ThrowIfNull(style);
        return style.Get(PropertyId.TransformStyle) is CssKeyword { Name: var name }
            && name.Equals("preserve-3d", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// CSS Transforms 2 §6.1: the used value of <c>transform-style</c> is
    /// preserve-3d only when no grouping property forces the box flat. The
    /// grouping properties are overflow other than visible or clip, opacity
    /// below 1, filter, clip-path, mask-image, isolation: isolate,
    /// mix-blend-mode other than normal, and paint containment, including
    /// the containment <c>content-visibility</c> applies.
    /// </summary>
    public static bool UsesPreserveThreeD(ComputedStyle style)
    {
        ArgumentNullException.ThrowIfNull(style);
        return PreservesThreeD(style) && !HasGroupingProperty(style);
    }

    /// <summary>True when <paramref name="box"/> takes part in 3D space through its used <c>transform-style</c>.</summary>
    internal static bool UsesPreserveThreeD(Box.Box box, TransformInputs inputs)
    {
        ArgumentNullException.ThrowIfNull(box);
        ArgumentNullException.ThrowIfNull(inputs);
        return inputs.StyleOf(box) is { } style && IsTransformable(box, style) && UsesPreserveThreeD(style);
    }

    /// <summary>
    /// The box's own matrix and its matrix under its parent's perspective,
    /// when the parent element has a perspective that applies to the box.
    /// </summary>
    internal static bool TryGetPerspectiveProjection(
        Box.Box box, TransformInputs inputs, out TransformMatrix own, out TransformMatrix projected)
    {
        ArgumentNullException.ThrowIfNull(box);
        ArgumentNullException.ThrowIfNull(inputs);
        own = default;
        projected = default;
        if (ParentPerspective(box, inputs) is null
            || inputs.StyleOf(box) is not { } style
            || !IsTransformable(box, style)
            || TryGetLocalMatrix(box, inputs) is not { } matrix)
        {
            return false;
        }

        own = HasTransformProperty(style) ? OwnMatrix(box, style) : TransformMatrix.Identity;
        projected = matrix;
        return true;
    }

    /// <summary>
    /// The box whose 3D rendering context <paramref name="box"/> takes part
    /// in: its parent element box when that box uses preserve-3d, else null.
    /// The box then paints as its own plane rather than into its parent's.
    /// </summary>
    public static Box.Box? ThreeDContextParent(Box.Box box, TransformInputs inputs)
    {
        ArgumentNullException.ThrowIfNull(box);
        ArgumentNullException.ThrowIfNull(inputs);
        return inputs.StyleOf(box) is { } boxStyle && IsTransformable(box, boxStyle)
            && ElementParent(box, out _, out _) is { } parent && UsesPreserveThreeD(parent, inputs)
            ? parent
            : null;
    }

    /// <summary>
    /// True when <paramref name="box"/> uses preserve-3d, its parent does
    /// not, and some box in the context leaves the root's plane. A context
    /// whose boxes all share one plane paints and hit-tests in paint order,
    /// exactly as a flat one does.
    /// </summary>
    public static bool EstablishesThreeDContext(Box.Box box, TransformInputs inputs)
    {
        ArgumentNullException.ThrowIfNull(box);
        ArgumentNullException.ThrowIfNull(inputs);
        return UsesPreserveThreeD(box, inputs) && ThreeDContextParent(box, inputs) is null
            && ContextHasDepth(box, inputs);
    }

    /// <summary>True when a box that takes part through <paramref name="member"/> has a transform that leaves the plane.</summary>
    private static bool ContextHasDepth(Box.Box member, TransformInputs inputs)
    {
        foreach (var child in member.Children)
        {
            if (child.Element is null && child.Generated is null)
            {
                // An anonymous wrapper's element children still take part through the member.
                if (ContextHasDepth(child, inputs))
                {
                    return true;
                }

                continue;
            }

            if (TryGetLocalMatrix(child, inputs) is { } matrix
                && (Math.Abs(matrix.M13) > 1e-9 || Math.Abs(matrix.M23) > 1e-9 || Math.Abs(matrix.M43) > 1e-9
                    || Math.Abs(matrix.M14) > 1e-9 || Math.Abs(matrix.M24) > 1e-9))
            {
                return true;
            }

            if (UsesPreserveThreeD(child, inputs) && ContextHasDepth(child, inputs))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasGroupingProperty(ComputedStyle style)
        => !IsVisibleOrClip(style.Get(PropertyId.OverflowX))
            || !IsVisibleOrClip(style.Get(PropertyId.OverflowY))
            || style.Get(PropertyId.Opacity) switch
            {
                CssNumber number => number.Value < 1,
                CssPercentage percentage => percentage.Value < 100,
                _ => false,
            }
            || style.Get(PropertyId.Filter) is not (null or CssKeyword { Name: "none" })
            || style.Get(PropertyId.BackdropFilter) is not (null or CssKeyword { Name: "none" })
            || style.Get(PropertyId.ClipPath) is CssClipPath { IsNone: false }
            || style.Get(PropertyId.MaskImage) is not (null or CssKeyword { Name: "none" })
            || style.Get(PropertyId.Isolation) is CssKeyword { Name: "isolate" }
            || style.Get(PropertyId.MixBlendMode) is CssKeyword { Name: not "normal" }
            || ContainsPaint(style.Get(PropertyId.Contain))
            || style.Get(PropertyId.ContentVisibility) is CssKeyword { Name: "auto" or "hidden" };

    private static bool IsVisibleOrClip(CssValue? value)
        => value is null or CssKeyword { Name: "visible" or "clip" };

    internal static bool ContainsPaint(CssValue? value) => value switch
    {
        CssKeyword { Name: "paint" or "strict" or "content" } => true,
        CssValueList list => list.Values.Any(ContainsPaint),
        _ => false,
    };

    /// <summary>
    /// The reference box of <c>transform-box</c> as an offset from the border
    /// box and a size. CSS boxes map <c>fill-box</c> to the content box and
    /// <c>stroke-box</c> and <c>view-box</c> to the border box.
    /// </summary>
    public static (double X, double Y, double Width, double Height) ReferenceBox(Box.Box box, ComputedStyle style)
    {
        ArgumentNullException.ThrowIfNull(box);
        ArgumentNullException.ThrowIfNull(style);
        var kind = style.Get(PropertyId.TransformBox) is CssKeyword { Name: var name } ? name.ToLowerInvariant() : "view-box";
        if (kind is "content-box" or "fill-box")
        {
            var left = box.Border.Left + box.Padding.Left;
            var top = box.Border.Top + box.Padding.Top;
            var right = box.Border.Right + box.Padding.Right;
            var bottom = box.Border.Bottom + box.Padding.Bottom;
            return (left, top, Math.Max(0, box.Frame.Width - left - right), Math.Max(0, box.Frame.Height - top - bottom));
        }

        return (0, 0, box.Frame.Width, box.Frame.Height);
    }

    /// <summary>The used <see cref="TransformContext"/> for the box's reference box.</summary>
    public static TransformContext Context(Box.Box box, ComputedStyle style)
    {
        var (_, _, width, height) = ReferenceBox(box, style);
        return new TransformContext(width, height);
    }

    private static TransformMatrix OwnMatrix(Box.Box box, ComputedStyle style)
    {
        var (refX, refY, width, height) = ReferenceBox(box, style);
        var context = Context(box, style);
        var (originX, originY, originZ) = TransformOrigin.Resolve(style.Get(PropertyId.TransformOrigin), width, height);
        originX += refX;
        originY += refY;

        var matrix = TransformMatrix.Translate(originX, originY, originZ);
        if (TransformParser.AsTranslate(style.Get(PropertyId.Translate)) is { } translate)
        {
            matrix = matrix.Multiply(translate.ToMatrix(context));
        }

        if (TransformParser.AsRotate(style.Get(PropertyId.Rotate)) is { } rotate)
        {
            matrix = matrix.Multiply(rotate.ToMatrix());
        }

        if (TransformParser.AsScale(style.Get(PropertyId.Scale)) is { } scale)
        {
            matrix = matrix.Multiply(scale.ToMatrix());
        }

        if (TransformParser.AsList(style.Get(PropertyId.Transform)) is { } list)
        {
            matrix = matrix.Multiply(list.ToMatrix(context));
        }

        return matrix.Multiply(TransformMatrix.Translate(-originX, -originY, -originZ));
    }

    /// <summary>
    /// CSS Transforms 2 §6: the containing element's <c>perspective</c> about
    /// its <c>perspective-origin</c>, in the child's coordinates. Anonymous
    /// boxes between the two pass the offset through. A scroll container
    /// moves its children by its scroll offset but keeps the origin on its
    /// own border box.
    /// </summary>
    private static TransformMatrix? ParentPerspective(Box.Box box, TransformInputs inputs)
    {
        var parent = ElementParent(box, out var offsetX, out var offsetY);
        if (parent is null || inputs.StyleOf(parent) is not { } style || !IsTransformable(parent, style)
            || style.Get(PropertyId.Perspective) is not CssLength depth)
        {
            return null;
        }

        var px = TransformContext.ToPx(depth);
        if (px < 0)
        {
            return null;
        }

        if (inputs.ScrollOffsets is { } scrollOffsets && parent.Element is { } scroller && BoxCoordinates.ScrollsContents(parent, style))
        {
            var (scrollX, scrollY) = scrollOffsets(scroller);
            offsetX -= scrollX;
            offsetY -= scrollY;
        }

        var (originX, originY, _) = TransformOrigin.Resolve(style.Get(PropertyId.PerspectiveOrigin), parent.Frame.Width, parent.Frame.Height);
        return TransformMatrix.Perspective(px).About(originX - offsetX, originY - offsetY);
    }

    /// <summary>
    /// The direct parent element's box, and the offset of <paramref name="box"/>'s
    /// border box from that box's border box. Null when the DOM parent has no box
    /// on the ancestor chain, as for a block hoisted out of an inline.
    /// </summary>
    private static Box.Box? ElementParent(Box.Box box, out double offsetX, out double offsetY)
    {
        offsetX = box.Frame.X;
        offsetY = box.Frame.Y;
        var parentElement = box.ParentThroughContents ?? box.Element?.ParentElement ?? box.Generated?.Origin;
        if (parentElement is null)
        {
            return null;
        }

        var parent = box.Parent;
        while (parent is not null)
        {
            offsetX += parent.Border.Left + parent.Padding.Left;
            offsetY += parent.Border.Top + parent.Padding.Top;
            if (parent is not { Element: null, Parent: not null })
            {
                return ReferenceEquals(parent.Element, parentElement) ? parent : null;
            }

            offsetX += parent.Frame.X;
            offsetY += parent.Frame.Y;
            parent = parent.Parent;
        }

        return null;
    }
}
