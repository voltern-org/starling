// SPDX-License-Identifier: Apache-2.0
using System.Collections.Frozen;
using Starling.Common.Image;
using Starling.Css.Cascade;
using Starling.Css.Properties;
using Starling.Css.Values;
using Starling.Layout;
using Starling.Layout.Box;
using Starling.Layout.Compositor;
using Starling.Layout.Tree;

namespace Starling.Paint.DisplayList;

public sealed partial class DisplayListBuilder
{
    // The viewport in page CSS px: the positioning area of a
    // `background-attachment: fixed` layer (CSS Backgrounds 3 §3.3).
    private Rect _fixedBackgroundArea;

    private static readonly FrozenSet<string> FixedBackgroundTransformHints = FrozenSet.ToFrozenSet(
        ["transform", "translate", "scale", "rotate", "perspective", "transform-style"],
        StringComparer.OrdinalIgnoreCase);

    // CSS Transforms 1 §2: a transform on the element or an ancestor turns a
    // fixed background into a scrolled one, and will-change reserves the same
    // containing block. The root's own background is the exception.
    private bool FixedBackgroundScrolls(Box box)
    {
        for (var current = box; current is not null; current = current.Parent)
        {
            if (_transformInputs.StyleOf(current) is not { } style)
            {
                continue;
            }

            if (BoxTransform.HasTransformProperty(style)
                || style.Get(PropertyId.Perspective) is not (null or CssKeyword { Name: "none" })
                || BoxTransform.PreservesThreeD(style)
                || style.WillChange(FixedBackgroundTransformHints))
            {
                return true;
            }
        }

        return false;
    }

    // Solid backgrounds snap to the device grid unless an inline fragment or
    // a transformed box paints them through its own transform.
    private bool BackgroundColorSnaps(Box box, Matrix2D current)
    {
        if (box is InlineBox { Metrics: not null })
        {
            return false;
        }

        if (_paintPlaneMatrix is not { } plane)
        {
            return current is { A: 1, B: 0, C: 0, D: 1 };
        }

        return TryAffineOnPlane(plane, out var affine)
            && Math.Abs(affine.B) <= 1e-12
            && Math.Abs(affine.C) <= 1e-12;
    }

    /// <summary>The border box of a background's box and its edge widths, in page CSS px.</summary>
    private readonly record struct BackgroundBoxes(Rect BorderBox, Edges Border, Edges Padding, CornerRadii Radii)
    {
        public static BackgroundBoxes Of(Box box, Rect borderBox, CornerRadii radii) => new(borderBox, box.Border, box.Padding, radii);

        /// <summary>[Spec] CSS Backgrounds 3 §3.7, §3.12: the border, padding or content box with its inner radii.</summary>
        public (Rect Rect, CornerRadii Radii) Area(BackgroundClip kind)
        {
            var (top, right, bottom, left) = kind switch
            {
                BackgroundClip.PaddingBox => (Border.Top, Border.Right, Border.Bottom, Border.Left),
                BackgroundClip.ContentBox => (Border.Top + Padding.Top, Border.Right + Padding.Right, Border.Bottom + Padding.Bottom, Border.Left + Padding.Left),
                _ => (0d, 0d, 0d, 0d),
            };
            if (top == 0 && right == 0 && bottom == 0 && left == 0)
            {
                return (BorderBox, Radii);
            }

            var rect = new Rect(
                BorderBox.X + left,
                BorderBox.Y + top,
                Math.Max(0, BorderBox.Width - left - right),
                Math.Max(0, BorderBox.Height - top - bottom));
            return (rect, Radii.IsZero ? Radii : ShrinkRadiiPerSide(Radii, top, right, bottom, left));
        }
    }

    private static BackgroundClip ToBox(BackgroundOrigin origin) => origin switch
    {
        BackgroundOrigin.BorderBox => BackgroundClip.BorderBox,
        BackgroundOrigin.ContentBox => BackgroundClip.ContentBox,
        _ => BackgroundClip.PaddingBox,
    };

    /// <summary>
    /// The glyphs that <c>background-clip: text</c> layers of a box paint
    /// through, gathered on first use.
    /// </summary>
    private sealed class TextClip(Func<IReadOnlyList<ClipGlyphRun>> collect)
    {
        private IReadOnlyList<ClipGlyphRun>? _runs;

        public IReadOnlyList<ClipGlyphRun> Runs => _runs ??= collect();
    }

    /// <summary>
    /// The text clip of <paramref name="box"/>, or null when none of its
    /// background layers clips to text. Descendant text boxes are placed from
    /// (<paramref name="contentX"/>, <paramref name="contentY"/>).
    /// </summary>
    private TextClip? TextClipFor(Box box, ComputedStyle style, double contentX, double contentY, Func<Box, ComputedStyle?>? styleOverride)
    {
        var any = style.BottomBackgroundClip == BackgroundClip.Text;
        foreach (var layer in style.BackgroundLayers)
        {
            any |= layer.Clip == BackgroundClip.Text;
        }

        if (!any)
        {
            return null;
        }

        return new TextClip(() =>
        {
            var runs = new List<ClipGlyphRun>();
            foreach (var child in box.Children)
            {
                CollectClipGlyphRuns(child, contentX, contentY, styleOverride, runs);
            }

            return runs;
        });
    }

    /// <summary>
    /// Emits the background color and image layers of <paramref name="box"/>
    /// inside <paramref name="fragment"/>. [Spec] CSS Backgrounds 3 §3.10: the
    /// color is clipped like the bottom layer. CSS Backgrounds 4 §3.8: a layer
    /// clipped to text paints in the border box through the glyphs of
    /// <paramref name="text"/>; with no text it paints nothing.
    /// </summary>
    private void EmitBackground(Box box, ComputedStyle style, BackgroundBoxes boxes, Rect fragment, DisplayList list, Matrix2D current, Rect? cull, IImageResolver? images, TextClip? text)
    {
        var group = new TextClipGroup(list, boxes, fragment, text);
        var color = style.GetColor(PropertyId.BackgroundColor);
        var bottomClip = style.BottomBackgroundClip;
        if (color.A > 0 && (bottomClip != BackgroundClip.Text || group.Open()))
        {
            var (colorRect, colorRadii) = boxes.Area(bottomClip == BackgroundClip.Text ? BackgroundClip.BorderBox : bottomClip);
            colorRect = Intersect(colorRect, fragment);
            if (colorRect.Width > 0 && colorRect.Height > 0)
            {
                // Inline decorations follow fractional glyph and border edges.
                var snap = BackgroundColorSnaps(box, current);
                var alignment = snap
                    ? FillRectPixelAlignment.SnapToDevicePixels
                    : FillRectPixelAlignment.Preserve;
                DisplayItem fill = colorRadii.IsZero
                    ? new FillRect(colorRect, color, alignment)
                    {
                        SnapTableCells = snap
                            && style.Get(PropertyId.Display) is CssKeyword { Name: "table-cell" }
                            && style.Get(PropertyId.BorderCollapse) is not CssKeyword { Name: "collapse" },
                    }
                    : new FillRoundedRect(colorRect, colorRadii, color);
                Emit(list, fill, colorRect, current, cull);
            }
        }

        EmitBackgroundLayers(box, style, boxes, fragment, canvas: null, list, current, cull, images, group);
        group.Close();
    }

    /// <summary>
    /// Brackets consecutive text-clipped background items in one glyph mask,
    /// so their antialiased glyph edges composite once.
    /// </summary>
    private sealed class TextClipGroup(DisplayList list, BackgroundBoxes boxes, Rect fragment, TextClip? text)
    {
        private int _push = -1;

        /// <summary>Opens the glyph mask if it is not open; false when the box has no text clip.</summary>
        public bool Open()
        {
            if (text is null)
            {
                return false;
            }

            if (_push < 0)
            {
                _push = list.Items.Count;
                list.Add(new PushMask(Intersect(boxes.BorderBox, fragment), boxes.Radii, new MaskSource.Glyphs(text.Runs), MaskModeKind.Alpha));
            }

            return true;
        }

        public void Close()
        {
            if (_push < 0)
            {
                return;
            }

            if (list.Items.Count == _push + 1 || text!.Runs.Count == 0)
            {
                list.TruncateTo(_push);
            }
            else
            {
                list.Add(PopMask.Instance);
            }

            _push = -1;
        }
    }

    /// <summary>
    /// Emits the background image layers of <paramref name="box"/>, bottom
    /// layer first so the first listed layer paints on top (CSS Backgrounds 3
    /// §3.1). <paramref name="fragment"/> limits the painting to one fragment
    /// of the box; <paramref name="canvas"/> replaces every painting area for
    /// the root background on the canvas (§3.11.1), where a text clip does
    /// not apply.
    /// </summary>
    private void EmitBackgroundLayers(Box box, ComputedStyle style, BackgroundBoxes boxes, Rect fragment, Rect? canvas, DisplayList list, Matrix2D current, Rect? cull, IImageResolver? images, TextClipGroup? textGroup)
    {
        var layers = style.BackgroundLayers;

        // Compositing 1 §3.4.3: one blend mode per layer, the list repeated
        // like the background longhands. This is where a layer composites
        // onto the layers below it.
        var blendModes = style.Get(PropertyId.BackgroundBlendMode);
        for (var i = layers.Count - 1; i >= 0; i--)
        {
            if (canvas is null && textGroup is not null)
            {
                if (layers[i].Clip != BackgroundClip.Text)
                {
                    textGroup.Close();
                }
                else if (!textGroup.Open())
                {
                    continue;
                }
            }

            var start = list.Items.Count;
            EmitBackgroundLayer(box, style, layers[i], boxes, fragment, canvas, list, current, cull, images);
            var mode = blendModes is CssValueList { Values.Count: > 0 } modes ? modes.Values[i % modes.Values.Count] : blendModes;
            BlendLayer(list, start, boxes.BorderBox, mode);
        }
    }

    private void EmitBackgroundLayer(Box box, ComputedStyle style, BackgroundLayer layer, BackgroundBoxes boxes, Rect fragment, Rect? canvas, DisplayList list, Matrix2D current, Rect? cull, IImageResolver? images)
    {
        var area = PositioningArea(box, style, layer, boxes, current);
        if (ResolveTileImage(layer.Image, images, style.GetColor(PropertyId.Color), area.Width, area.Height, style.ImageRendering) is not var (image, natural))
        {
            return;
        }

        var tiling = BackgroundGeometry.Tile(layer, area, natural);
        if (tiling is not { } tiles)
        {
            return;
        }

        var (paint, radii) = canvas is { } canvasArea
            ? (canvasArea, CornerRadii.None)
            : boxes.Area(layer.Clip == BackgroundClip.Text ? BackgroundClip.BorderBox : layer.Clip);
        paint = Intersect(paint, fragment);
        if (radii.IsZero)
        {
            // A tile that does not repeat on an axis bounds the painted area,
            // which keeps the item's cull bounds tight.
            paint = Intersect(paint, new Rect(
                tiles.X.Repeats ? paint.X : tiles.X.Origin,
                tiles.Y.Repeats ? paint.Y : tiles.Y.Origin,
                tiles.X.Repeats ? paint.Width : tiles.X.Size,
                tiles.Y.Repeats ? paint.Height : tiles.Y.Size));
        }

        if (paint.Width <= 0 || paint.Height <= 0)
        {
            return;
        }

        Emit(list, new DrawBackgroundLayer(paint, radii, image, tiles), paint, current, cull);
    }

    /// <summary>
    /// Emits the border image of a box whose border box is
    /// <paramref name="borderBox"/> and border widths <paramref name="border"/>.
    /// Returns false when the style has no border image or its image is not
    /// available, so the normal border paints instead (CSS Backgrounds 3 §6.2).
    /// </summary>
    private static bool TryEmitBorderImage(ComputedStyle style, Rect borderBox, Edges border, DisplayList list, Matrix2D current, Rect? cull, IImageResolver? images)
    {
        if (TryLayoutBorderImage(style, borderBox, border, images) is not { } item)
        {
            return false;
        }

        if (item.Regions.Count > 0)
        {
            Emit(list, item, item.Bounds, current, cull);
        }

        return true;
    }

    /// <summary>The border image item for a border box, or null when the
    /// style has no border image or its image is not available.</summary>
    private static DrawBorderImage? TryLayoutBorderImage(ComputedStyle style, Rect borderBox, Edges border, IImageResolver? images)
    {
        if (style.BorderImage is not { } borderImage || ResolveTileImage(borderImage.Source, images,
            style.GetColor(PropertyId.Color), borderBox.Width, borderBox.Height, style.ImageRendering) is not var (image, natural))
        {
            return null;
        }

        var (area, imageWidth, imageHeight, regions) = BorderImageGeometry.Layout(borderImage, borderBox, border, natural);
        return new DrawBorderImage(area, image, imageWidth, imageHeight, regions);
    }

    // The tile image and its natural size in CSS px, if it has one; null
    // when the layer has nothing to paint.
    private static (BackgroundTileImage Image, NaturalSize Natural)? ResolveTileImage(
        BackgroundImage source, IImageResolver? images, CssColor currentColor, double defaultWidth, double defaultHeight,
        ImageRendering rendering)
    {
        switch (source)
        {
            case BackgroundImage.Solid solid:
                return (new BackgroundTileImage.Solid(solid.Color ?? currentColor), default);
            case BackgroundImage.CrossFade fade:
                return ResolveCrossFade(fade, images, currentColor, defaultWidth, defaultHeight, rendering);
            case BackgroundImage.Gradient { Value.IsPaintable: true } gradient:
                return (new BackgroundTileImage.Gradient(gradient.Value), default);
            case BackgroundImage.Url url when images is not null
                && images.TryResolveUrl(url.Value, out var resolved):
                switch (resolved is AnimatedImage animated ? animated.Current : resolved)
                {
                    case DecodedImage { Width: > 0, Height: > 0 } decoded:
                        // [Spec] CSS Images 4 §2.2: an image-set() candidate's
                        // resolution divides its natural size.
                        return (new BackgroundTileImage.Raster(decoded) { Rendering = rendering },
                            NaturalSize.Of(decoded.IntrinsicWidth / url.Resolution, decoded.IntrinsicHeight / url.Resolution));
                    case VectorImage vector:
                        var natural = vector.Natural;
                        return (new BackgroundTileImage.Vector(vector), NaturalSize.Partial(natural.Width / url.Resolution, natural.Height / url.Resolution, natural.Ratio));
                    default:
                        return null;
                }
            case BackgroundImage.ImageSet set:
                var chosen = images is null
                    ? CssBackground.SelectImageSetOption(set.Options, deviceScale: 1, isTypeSupported: static _ => true)
                    : images.SelectImageSetOption(set.Options);
                return chosen is null or BackgroundImage.ImageSet ? null
                    : ResolveTileImage(chosen, images, currentColor, defaultWidth, defaultHeight, rendering);
            default:
                return null;
        }
    }

    /// <summary>[Spec] CSS Backgrounds 3 §3.3, §3.7: the area that position and size resolve against.</summary>
    private Rect PositioningArea(Box box, ComputedStyle style, BackgroundLayer layer, BackgroundBoxes boxes, Matrix2D current)
    {
        switch (layer.Attachment)
        {
            // Chrome and Firefox treat a fixed background under a transform as scroll.
            case BackgroundAttachment.Fixed when !FixedBackgroundScrolls(box) && current is { A: 1, B: 0, C: 0, D: 1 }:
                return new Rect(_fixedBackgroundArea.X - current.E, _fixedBackgroundArea.Y - current.F, _fixedBackgroundArea.Width, _fixedBackgroundArea.Height);

            case BackgroundAttachment.Local when box.Element is { } element && BoxCoordinates.ScrollsOverflow(style):
                {
                    // The background scrolls with the content and spans the
                    // scrollable overflow area.
                    var (area, _) = boxes.Area(ToBox(layer.Origin));
                    var (scrollX, scrollY) = _scrollOffsets?.Invoke(element) ?? (0, 0);
                    var extraWidth = 0d;
                    var extraHeight = 0d;
                    if (box.ScrollExtentValid)
                    {
                        extraWidth = Math.Max(0, box.ScrollExtentRight - (box.Frame.Width - box.Border.Right));
                        extraHeight = Math.Max(0, box.ScrollExtentBottom - (box.Frame.Height - box.Border.Bottom));
                    }

                    return new Rect(area.X - scrollX, area.Y - scrollY, area.Width + extraWidth, area.Height + extraHeight);
                }

            default:
                return boxes.Area(ToBox(layer.Origin)).Rect;
        }
    }

    private static Rect Intersect(Rect a, Rect b)
    {
        var left = Math.Max(a.X, b.X);
        var top = Math.Max(a.Y, b.Y);
        var right = Math.Min(a.Right, b.Right);
        var bottom = Math.Min(a.Bottom, b.Bottom);
        return new Rect(left, top, Math.Max(0, right - left), Math.Max(0, bottom - top));
    }
}
