// SPDX-License-Identifier: Apache-2.0
using System.Numerics;
using Starling.Dom;
using Starling.Layout;
using Starling.Paint.Svg;

namespace Starling.Paint.DisplayList;

/// <summary>
/// Resolves <c>clip-path: url(#id)</c> on a CSS box to the SVG
/// <c>&lt;clipPath&gt;</c> it names (CSS Masking 1 §14.3.5). The user space
/// origin is the top left of the border box, and objectBoundingBox units
/// span the border box.
/// </summary>
internal static class ClipPathReference
{
    /// <summary>
    /// The clip region, or null when <paramref name="id"/> does not name a
    /// <c>&lt;clipPath&gt;</c> in the document of <paramref name="element"/>,
    /// in which case the property applies no clip.
    /// </summary>
    public static ClipShape? Resolve(Element? element, string? id, Rect borderBox)
    {
        if (element?.OwnerDocument is not { } document || string.IsNullOrEmpty(id)
            || document.GetElementById(id) is not { } clip
            || !string.Equals(clip.LocalName, "clipPath", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var scene = InlineSvgScene.For(document);
        if (scene.NodeOrMarkup(clip) is not SvgNode.ClipPath clipNode)
        {
            return null;
        }

        var size = new Vector2((float)borderBox.Width, (float)borderBox.Height);
        return SvgRenderer.ClipPathRegion(
            clipNode,
            scene.LooseReferences,
            size,
            new RectangleF(0, 0, size.X, size.Y),
            Matrix3x2.CreateTranslation((float)borderBox.X, (float)borderBox.Y));
    }
}
