using Starling.Common.Image;
using Starling.Css.Cascade;
using Starling.Css.Properties;
using Starling.Css.Transforms;
using Starling.Css.Values;
using Starling.Layout;
using Starling.Layout.Box;
using Starling.Layout.Text;

namespace Starling.Paint.DisplayList;

/// <summary>
/// Discriminated union of paint operations. Painters replay these in order to
/// produce the final raster. Decoupling paint from layout this way lets us
/// cache, diff, and serialize the paint stream.
/// </summary>
public abstract record DisplayItem;

public enum FillRectPixelAlignment
{
    Preserve,
    SnapToDevicePixels,
}

public sealed record FillRect(Rect Bounds, CssColor Color, FillRectPixelAlignment PixelAlignment) : DisplayItem
{
    /// <summary>With <see cref="FillRectPixelAlignment.SnapToDevicePixels"/>, snaps each edge to a
    /// quarter-pixel grid before rounding halves away from zero, so fractional table cells keep
    /// stable shared edges.</summary>
    public bool SnapTableCells { get; init; }
}

public sealed record StrokeRect(Rect Bounds, CssColor Color, double Width) : DisplayItem;

/// <summary>
/// Draws a shaped text run with its alphabetic baseline at
/// <see cref="BaselineY"/> and its start at <see cref="X"/>.
/// </summary>
public sealed record DrawText : DisplayItem
{
    public required string Text { get; init; }

    public required double X { get; init; }

    public required double BaselineY { get; init; }

    public required double FontSize { get; init; }

    public required CssColor Color { get; init; }

    public required FontSpec Font { get; init; }

    /// <summary>The layout-time shaped run, or <see langword="null"/> when the backend must shape <see cref="Text"/> itself.</summary>
    public ShapedRun? Shaped { get; init; }
}

/// <summary>
/// Blit a decoded image into <paramref name="Bounds"/>. <paramref name="Source"/>
/// is a backend-neutral <see cref="DecodedImage"/> (straight RGBA8888); the
/// paint backend reads its pixels directly. If <c>Bounds</c> differs from the
/// source's native size the backend resamples. When
/// <paramref name="SourceRect"/> is non-null, only that sub-rectangle of the
/// source pixels is blitted — used for CSS sprite-sheet painting where
/// <c>background-position</c> picks a slice out of a larger image.
/// </summary>
public sealed record DrawImage(Rect Bounds, DecodedImage Source, Rect? SourceRect = null) : DisplayItem;

/// <summary>
/// Draws a vector image whose whole viewport fills <paramref name="ImageRect"/>,
/// showing only the part inside <paramref name="Bounds"/>. The backend
/// rasterizes it at the device size <paramref name="ImageRect"/> covers.
/// </summary>
/// <param name="Bounds">The visible part, in CSS px.</param>
/// <param name="Image">The image.</param>
/// <param name="ImageRect">The rectangle the image's viewport maps onto, in CSS px.</param>
public sealed record DrawVectorImage(Rect Bounds, VectorImage Image, Rect ImageRect) : DisplayItem
{
    /// <summary>Use the larger axis scale so neither axis loses detail before projection.</summary>
    public (int Width, int Height, float Scale) RasterSize(Matrix2D transform, float scale)
    {
        var sx = Math.Sqrt(transform.A * transform.A + transform.B * transform.B);
        var sy = Math.Sqrt(transform.C * transform.C + transform.D * transform.D);
        var maximum = Math.Max(sx, sy);
        var deviceScale = scale * (double.IsFinite(maximum) && maximum > 0 ? maximum : 1);
        return VectorImage.LimitRaster(Math.Max(1, (int)Math.Ceiling(ImageRect.Width * deviceScale)),
            Math.Max(1, (int)Math.Ceiling(ImageRect.Height * deviceScale)), (float)deviceScale);
    }
}

/// <summary>
/// Pushes a 2D affine <paramref name="Matrix"/> onto the backend's transform
/// stack. Subsequent paint items between this <see cref="PushTransform"/> and
/// its matching <see cref="PopTransform"/> are rendered with <c>current ×
/// Matrix</c> applied — left-to-right composition matches CSS Transforms 1
/// §6.1 (the outer push applies last, so a nested transform sees its parent's
/// matrix as the surrounding coordinate frame).
/// <para>
/// The <see cref="DisplayListBuilder"/> pre-bakes the box's
/// <c>transform-origin</c> into the matrix
/// (<c>T(+origin) × M × T(-origin)</c>), so the backend just applies the
/// composed matrix verbatim — it does not need to know the box geometry.
/// </para>
/// </summary>
public sealed record PushTransform(Matrix2D Matrix) : DisplayItem;

/// <summary>Pops the most recent <see cref="PushTransform"/> off the backend stack.</summary>
public sealed record PopTransform : DisplayItem
{
    public static PopTransform Instance { get; } = new();
}

/// <summary>
/// Opens a group painted on a plane that <paramref name="Matrix"/> maps in
/// 3D, so no 2D matrix can draw it. The backend renders the items up
/// to the matching <see cref="PopPlane"/> flat into a layer covering
/// <paramref name="Bounds"/> and the items' painted extent, then warps the
/// layer onto the canvas through <c>current × Matrix</c>. Points behind the
/// viewer paint nothing.
/// </summary>
public sealed record PushPlane(TransformMatrix Matrix, Rect Bounds) : DisplayItem
{
    /// <summary>The part of the plane to paint, in the items' coordinates; null paints all of it.</summary>
    public PlaneClip? Clip { get; init; }

    /// <summary>
    /// The plane this group is a piece of. Pieces with the same layer hold
    /// the same items, so a render rasterizes them once; null when the group
    /// is the whole plane.
    /// </summary>
    public PlaneLayer? Layer { get; init; }
}

/// <summary>Identifies one plane whose pieces share a rendered layer.</summary>
public sealed class PlaneLayer
{
}

/// <summary>Closes the most recent <see cref="PushPlane"/> group.</summary>
public sealed record PopPlane : DisplayItem
{
    public static PopPlane Instance { get; } = new();
}

/// <summary>
/// Pushes an axis-aligned page-coordinate clip region onto the backend's
/// clip stack. Subsequent draw items are masked to the intersection of every
/// clip currently on the stack. Used by <see cref="DisplayListBuilder"/> to
/// implement <c>overflow: hidden</c>/<c>clip</c>/<c>scroll</c>/<c>auto</c> —
/// the box's border-box clip is opened on descent and closed
/// (<see cref="PopClip"/>) on ascent so content that overflows the box never
/// paints outside it.
/// <para>
/// When <paramref name="Radii"/> is non-zero the clip region is a rounded
/// rectangle (CSS Backgrounds 3 §5 corner radii); the backend clips to the
/// rounded shape so descendants respect <c>border-radius</c> clipping
/// (CSS Overflow 3 §2.4 — a box with a rounded border that also clips clips
/// children to the rounded inner edge).
/// </para>
/// </summary>
public sealed record PushClip(Rect Bounds, CornerRadii Radii) : DisplayItem
{
    /// <summary>Constructs a plain rectangular clip (no rounding).</summary>
    public PushClip(Rect Bounds) : this(Bounds, CornerRadii.None) { }
}

/// <summary>Pops the most recent <see cref="PushClip"/> off the backend clip stack.</summary>
public sealed record PopClip : DisplayItem
{
    public static PopClip Instance { get; } = new();
}

/// <summary>
/// One background image layer (CSS Backgrounds 3 §3): <see cref="Image"/>
/// tiled per <see cref="Tiling"/> and painted inside
/// <see cref="PaintingArea"/>, whose corners <see cref="Radii"/> round. The
/// backend rasterizes one tile and fills the painting area in one pass, so the
/// cost does not grow with the number of tiles. The layer composites onto
/// what is already painted with source-over.
/// </summary>
public sealed record DrawBackgroundLayer(Rect PaintingArea, CornerRadii Radii, BackgroundTileImage Image, BackgroundTiling Tiling) : DisplayItem;

/// <summary>
/// A border image (CSS Backgrounds 3 §6): each of up to nine
/// <see cref="Regions"/> is filled with tiles that show one slice of
/// <see cref="Image"/>. <see cref="ImageWidth"/> and <see cref="ImageHeight"/>
/// are the image's size in CSS px, the units of each region's slice; a
/// gradient is drawn at that size. <see cref="Bounds"/> is the border image
/// area, which the outset can extend past the border box.
/// </summary>
public sealed record DrawBorderImage(Rect Bounds, BackgroundTileImage Image, double ImageWidth, double ImageHeight, IReadOnlyList<BorderImageRegion> Regions) : DisplayItem;

/// <summary>
/// One border image region: <see cref="Area"/> in page CSS px, filled with
/// tiles placed per <see cref="Tiling"/>, each showing the part
/// <see cref="Slice"/> of the image.
/// </summary>
public readonly record struct BorderImageRegion(Rect Area, Rect Slice, BackgroundTiling Tiling);

/// <summary>The image one background tile shows, stretched to the tile size.</summary>
public abstract record BackgroundTileImage
{
    private BackgroundTileImage()
    {
    }

    /// <summary>A decoded raster image.</summary>
    public sealed record Raster(DecodedImage Source) : BackgroundTileImage
    {
        /// <summary>Interpolation for the tile after fitting and slicing.</summary>
        public ImageRendering Rendering { get; init; }
    }

    /// <summary>A vector image, drawn at the tile's device size.</summary>
    public sealed record Vector(VectorImage Source) : BackgroundTileImage;

    /// <summary>A CSS <c>&lt;gradient&gt;</c> (CSS Images 3 §3) drawn into the tile box.</summary>
    public sealed record Gradient(CssGradient Value) : BackgroundTileImage;

    public sealed record Solid(CssColor Color) : BackgroundTileImage;

    public readonly record struct Part(BackgroundTileImage Image, double Weight);

    public sealed record CrossFade(IReadOnlyList<Part> Parts) : BackgroundTileImage;
}

/// <summary>Where background tiles sit on both axes, in page CSS px.</summary>
public readonly record struct BackgroundTiling(BackgroundTileAxis X, BackgroundTileAxis Y);

/// <summary>
/// The tiles along one axis: a tile of <see cref="Size"/> starts at
/// <see cref="Origin"/>; when <see cref="Repeats"/> it repeats every
/// <see cref="Step"/> in both directions, and a step longer than the tile
/// leaves a transparent gap (<c>background-repeat: space</c>).
/// </summary>
public readonly record struct BackgroundTileAxis
{
    /// <summary>Tiles of <paramref name="size"/> from <paramref name="origin"/>, every <paramref name="step"/> when <paramref name="repeats"/>.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="size"/> is not positive, or <paramref name="step"/> is shorter than it.</exception>
    public BackgroundTileAxis(double origin, double size, double step, bool repeats)
    {
        if (!(size > 0) || double.IsInfinity(size))
        {
            throw new ArgumentOutOfRangeException(nameof(size), size, "A tile needs a positive, finite size.");
        }

        if (!(step >= size) || double.IsInfinity(step))
        {
            throw new ArgumentOutOfRangeException(nameof(step), step, "A tile step cannot be shorter than the tile.");
        }

        Origin = origin;
        Size = size;
        Step = step;
        Repeats = repeats;
    }

    public double Origin { get; }

    public double Size { get; }

    public double Step { get; }

    public bool Repeats { get; }

    /// <summary>One tile that does not repeat.</summary>
    public static BackgroundTileAxis Single(double origin, double size) => new(origin, size, size, repeats: false);
}
// ---------------------------------------------------------------------------
// wp:M5-css-14 — border-radius painting + box-shadow.
// Appended at the end per the shared-paint-file etiquette (DisplayItem.cs is
// shared with the gradients and text-decoration WPs).
// ---------------------------------------------------------------------------

/// <summary>
/// The four corner radii of a box, in CSS px, in
/// <c>top-left, top-right, bottom-right, bottom-left</c> order — the same order
/// the <c>border-*-radius</c> longhands and the <c>border-radius</c> shorthand
/// use. Each corner carries a horizontal (<c>Rx</c>) and vertical (<c>Ry</c>)
/// radius in CSS pixels.
/// </summary>
public readonly record struct CornerRadii(
    double TopLeftX, double TopLeftY,
    double TopRightX, double TopRightY,
    double BottomRightX, double BottomRightY,
    double BottomLeftX, double BottomLeftY)
{
    /// <summary>All corners square (no rounding).</summary>
    public static CornerRadii None { get; } = default;

    /// <summary>Builds uniform circular radii from one per-corner length each.</summary>
    public static CornerRadii Uniform(double topLeft, double topRight, double bottomRight, double bottomLeft)
        => new(topLeft, topLeft, topRight, topRight, bottomRight, bottomRight, bottomLeft, bottomLeft);

    /// <summary>True when every corner radius is zero (a plain rectangle).</summary>
    public bool IsZero =>
        TopLeftX <= 0 && TopLeftY <= 0 &&
        TopRightX <= 0 && TopRightY <= 0 &&
        BottomRightX <= 0 && BottomRightY <= 0 &&
        BottomLeftX <= 0 && BottomLeftY <= 0;

    /// <summary>
    /// Reads the four <c>border-*-radius</c> longhands off the style, resolves
    /// each to CSS px against the box dimensions, and clamps them so adjacent
    /// radii never overlap (CSS Backgrounds 3 §5.1: if the sum of two radii on a
    /// side exceeds that side's length, all radii are scaled down by the same
    /// factor). Returns <see cref="CornerRadii.None"/> when every corner is
    /// square.
    /// </summary>
    public static CornerRadii FromStyle(ComputedStyle style, double width, double height)
    {
        var tl = Resolve(style.Get(PropertyId.BorderTopLeftRadius));
        var tr = Resolve(style.Get(PropertyId.BorderTopRightRadius));
        var br = Resolve(style.Get(PropertyId.BorderBottomRightRadius));
        var bl = Resolve(style.Get(PropertyId.BorderBottomLeftRadius));
        var horizontal = Math.Max(tl.X + tr.X, bl.X + br.X);
        var vertical = Math.Max(tl.Y + bl.Y, tr.Y + br.Y);
        var scale = Math.Min(SafeRatio(width, horizontal), SafeRatio(height, vertical));
        return new CornerRadii(tl.X * scale, tl.Y * scale, tr.X * scale, tr.Y * scale,
            br.X * scale, br.Y * scale, bl.X * scale, bl.Y * scale);

        (double X, double Y) Resolve(CssValue value)
        {
            var (x, y) = value is CssValueList { Values: [var rx, var ry] } ? (rx, ry) : (value, value);
            var horizontal = ResolveAxis(x, width);
            var vertical = ResolveAxis(y, height);
            return horizontal <= 0 || vertical <= 0 ? default : (horizontal, vertical);
        }
    }

    public static CornerRadii FromBlockFragment(ComputedStyle style, BlockFragment fragment)
    {
        var bounds = fragment.BorderBox;
        var radii = FromStyle(style, bounds.Width, bounds.Height);
        if (radii.IsZero || style.Get(PropertyId.BoxDecorationBreak) is CssKeyword { Name: "clone" })
        {
            return radii;
        }

        var edges = fragment.SliceEdges(new Edges(1, 1, 1, 1));
        var topLeft = edges.Top != 0 && edges.Left != 0;
        var topRight = edges.Top != 0 && edges.Right != 0;
        var bottomLeft = edges.Bottom != 0 && edges.Left != 0;
        var bottomRight = edges.Bottom != 0 && edges.Right != 0;
        return new CornerRadii(
            topLeft ? radii.TopLeftX : 0, topLeft ? radii.TopLeftY : 0,
            topRight ? radii.TopRightX : 0, topRight ? radii.TopRightY : 0,
            bottomRight ? radii.BottomRightX : 0, bottomRight ? radii.BottomRightY : 0,
            bottomLeft ? radii.BottomLeftX : 0, bottomLeft ? radii.BottomLeftY : 0);
    }

    private static double SafeRatio(double available, double requested)
        => requested <= 0 ? 1d : Math.Min(1d, available / requested);

    private static double ResolveAxis(CssValue value, double basis) => value switch
    {
        CssLength len => Starling.Layout.Block.BlockLayout.ToPx(len),
        CssPercentage pct => basis * pct.Value / 100d,
        CssNumber number => number.Value,
        CssCalc calc when calc.Resolve(CssResolutionContext.Default with { PercentageBasisPx = basis }) is CssLength length
            => Starling.Layout.Block.BlockLayout.ToPx(length),
        _ => 0,
    };
}

/// <summary>
/// Fills <paramref name="Bounds"/> with <paramref name="Color"/>, rounding the
/// corners by <paramref name="Radii"/> (CSS Backgrounds 3 §5). When the radii
/// are all zero this is equivalent to a <see cref="FillRect"/>; the painter may
/// short-circuit to a plain rectangle in that case.
/// </summary>
public sealed record FillRoundedRect(Rect Bounds, CornerRadii Radii, CssColor Color) : DisplayItem;

/// <summary>
/// Strokes the rounded-rect path described by <paramref name="Bounds"/> and
/// <paramref name="Radii"/> with a pen of <paramref name="Width"/> CSS px in
/// <paramref name="Color"/>. Used by the builder to paint a uniform rounded
/// border as a single centre-line ring; mixed per-side rounded borders are not
/// yet expressed through this primitive.
/// </summary>
public sealed record StrokeRoundedRect(Rect Bounds, CornerRadii Radii, CssColor Color, double Width) : DisplayItem;

/// <summary>
/// Casts a single outer drop shadow for a (possibly rounded) box per CSS
/// Backgrounds 3 §6. The shadow silhouette is <paramref name="Bounds"/> grown
/// by <paramref name="Spread"/> on every side (its corner radii grow with it),
/// translated by (<paramref name="OffsetX"/>, <paramref name="OffsetY"/>), and
/// softened by a Gaussian whose standard deviation is <paramref name="Blur"/>/2
/// (the spec defines the blur radius as one standard deviation × 2). When
/// <paramref name="Inset"/> is true the layer is an inner shadow (§7.1.1):
/// <paramref name="Bounds"/> then carries the element's PADDING box and
/// <paramref name="Radii"/> the padding-box (inner) radii. The painter fills
/// the ring between the inner silhouette — the padding box translated by the
/// offset and shrunk by <paramref name="Spread"/> on every side — and the
/// padding edge, blurred, clipped to the (rounded) padding box. A positive
/// <paramref name="OffsetX"/> shifts the silhouette right and thickens the
/// LEFT shadow band.
/// </summary>
public sealed record DrawBoxShadow(
    Rect Bounds,
    CornerRadii Radii,
    double OffsetX,
    double OffsetY,
    double Blur,
    double Spread,
    CssColor Color,
    bool Inset) : DisplayItem;
// ---------------------------------------------------------------------------
// CSS Text Decoration 3 (wp:M5-css-15): real decoration lines + text-shadow.
// Appended at the end of the file per shared-paint-file etiquette.
// ---------------------------------------------------------------------------

/// <summary>
/// Which decoration lines to draw (CSS Text Decoration 3 §2.1
/// <c>text-decoration-line</c>). Combinable, so this is a [Flags] set.
/// </summary>
[Flags]
public enum TextDecorationLines
{
    None = 0,
    Underline = 1 << 0,
    Overline = 1 << 1,
    LineThrough = 1 << 2,
}

/// <summary>
/// Stroke style for a decoration line (CSS Text Decoration 3 §2.2
/// <c>text-decoration-style</c>).
/// </summary>
public enum TextDecorationStyleKind
{
    Solid,
    Double,
    Dotted,
    Dashed,
    Wavy,
}

internal enum UnderlinePosition
{
    Auto,
    FromFont,
    Under,
    Over,
}

/// <summary>
/// Paints one or more decoration lines (underline / overline / line-through)
/// across a single text run (CSS Text Decoration 3 §2). The run is described by
/// its left edge <see cref="X"/>, <see cref="Width"/>, the glyph
/// baseline <see cref="BaselineY"/>, and the <see cref="FontSize"/> so
/// the backend can resolve vertical positions from font metrics.
/// A zero <see cref="Thickness"/> selects the font's underline thickness.
/// </summary>
public sealed record DrawTextDecoration : DisplayItem
{
    public required double X { get; init; }

    public required double Width { get; init; }

    public required double BaselineY { get; init; }

    public required double FontSize { get; init; }

    public required CssColor Color { get; init; }

    public required TextDecorationLines Lines { get; init; }

    public required TextDecorationStyleKind Style { get; init; }

    public required double Thickness { get; init; }

    public required double UnderlineOffset { get; init; }

    internal bool AutomaticOffset { get; init; }

    internal UnderlinePosition Position { get; init; }

    internal DrawText? Ink { get; init; }

    internal bool SkipIdeographicInk { get; init; }

    internal Rect InkBounds
    {
        get
        {
            var reach = FontSize + Math.Abs(UnderlineOffset) + 3 * Math.Max(1, Thickness);
            return new Rect(X, BaselineY - reach, Width, 2 * reach);
        }
    }

    public required FontSpec Font { get; init; }
}

/// <summary>
/// One layer of <c>text-shadow</c> (CSS Text Decoration 4 §5).
/// Outer shadows precede text and decorations. Inset shadows follow them.
/// </summary>
public sealed record DrawTextShadow : DisplayItem
{
    public required string Text { get; init; }

    public required double X { get; init; }

    public required double BaselineY { get; init; }

    public required double FontSize { get; init; }

    public required CssColor Color { get; init; }

    public required double OffsetX { get; init; }

    public required double OffsetY { get; init; }

    public required double Blur { get; init; }

    public double Spread { get; init; }

    public bool Inset { get; init; }

    internal IReadOnlyList<DrawTextDecoration> Decorations { get; init; } = [];

    internal Rect InkBounds(double width)
    {
        double left = X, right = X + width, top = BaselineY - FontSize, bottom = BaselineY + FontSize * .3;
        foreach (var item in Decorations)
        {
            var line = item.InkBounds;
            left = Math.Min(left, line.X);
            right = Math.Max(right, line.Right);
            top = Math.Min(top, line.Y);
            bottom = Math.Max(bottom, line.Bottom);
        }
        if (Inset)
        {
            return new Rect(left, top, right - left, bottom - top);
        }
        var padding = Spread + Blur;
        return new Rect(left + OffsetX - padding, top + OffsetY - padding,
            right - left + 2 * padding, bottom - top + 2 * padding);
    }

    public required FontSpec Font { get; init; }

    /// <summary>The layout-time shaped run, or <see langword="null"/> when the backend must shape <see cref="Text"/> itself.</summary>
    public ShapedRun? Shaped { get; init; }
}

// ---------------------------------------------------------------------------
// CSS Backgrounds 3 §3.8 — `background-clip: text`. Appended at the end per the
// shared-paint-file etiquette.
// ---------------------------------------------------------------------------

/// <summary>
/// One glyph run gathered from a descendant text box, in document-space
/// coordinates. Carries the same shaping data as <see cref="DrawText"/> so the
/// backend can render the run identically — here it is used as an alpha mask
/// for a <c>background-clip: text</c> fill rather than as visible foreground
/// text. <paramref name="X"/> and <paramref name="BaselineY"/> place the run as
/// in <see cref="DrawText"/>.
/// </summary>
public readonly record struct ClipGlyphRun(
    string Text,
    double X,
    double BaselineY,
    double FontSize,
    FontSpec Font,
    ShapedRun? Shaped);

// ---------------------------------------------------------------------------
// CSS Masking 1 §6 — `mask-image` (and the `-webkit-mask-*` aliases). Appended
// at the end per the shared-paint-file etiquette.
// ---------------------------------------------------------------------------

/// <summary>
/// How the mask's alpha is derived from the mask source (CSS Masking 1 §6.1
/// <c>mask-mode</c>). <see cref="Alpha"/> uses the source's alpha channel directly;
/// <see cref="Luminance"/> converts each pixel to luminance and uses that as the
/// mask value; <see cref="MatchSource"/> picks alpha for raster images (default).
/// </summary>
public enum MaskModeKind
{
    /// <summary>Use the source alpha channel as the mask value.</summary>
    Alpha,
    /// <summary>Use linearised luminance of the source as the mask value.</summary>
    Luminance,
    /// <summary>Default: alpha for raster images (same as Alpha for decoded bitmaps).</summary>
    MatchSource,
}

/// <summary>
/// Opens an offscreen compositing layer limited to <paramref name="Bounds"/>,
/// whose corners <paramref name="Radii"/> round. The items up to the matching
/// <see cref="PopMask"/> render into it; the layer is then multiplied by the
/// mask value of <paramref name="Source"/> (its alpha, or its luminance per
/// <paramref name="Mode"/>) and composited onto the canvas. CSS Masking 1 §5
/// uses it for <c>mask-image</c> on a whole element, and CSS Backgrounds 4
/// §3.8 for <c>background-clip: text</c>.
/// </summary>
public sealed record PushMask(Rect Bounds, CornerRadii Radii, MaskSource Source, MaskModeKind Mode) : DisplayItem;

/// <summary>What a <see cref="PushMask"/> group is masked by.</summary>
public abstract record MaskSource
{
    private MaskSource()
    {
    }

    /// <summary>An image tiled like a background layer, in page CSS px.</summary>
    public sealed record Tiled(BackgroundTileImage Image, BackgroundTiling Tiling) : MaskSource;

    /// <summary>The coverage of text glyphs.</summary>
    public sealed record Glyphs(IReadOnlyList<ClipGlyphRun> Runs) : MaskSource;
}

/// <summary>Pops the most recent <see cref="PushMask"/> off the mask stack.</summary>
public sealed record PopMask : DisplayItem
{
    public static PopMask Instance { get; } = new();
}

// ---------------------------------------------------------------------------
// CSS Masking 1 §7 — `clip-path` basic shapes. Appended at the end per the
// shared-paint-file etiquette.
// ---------------------------------------------------------------------------

/// <summary>
/// Pushes a <c>clip-path</c> region, in page px, onto the backend clip
/// stack. Every item until the matching <see cref="PopClipPath"/> is clipped
/// to <see cref="Shape"/>, the same region hit testing uses.
/// </summary>
public sealed record PushClipPath(ClipShape Shape) : DisplayItem;

/// <summary>Pops the most recent <see cref="PushClipPath"/> off the clip stack.</summary>
public sealed record PopClipPath : DisplayItem
{
    public static PopClipPath Instance { get; } = new();
}

// ---------------------------------------------------------------------------
// CSS Backgrounds 3 §4.2 border-style (dashed / dotted / double) and CSS UI 4
// §3 outline painting. Appended at the end per the shared-paint-file etiquette.
// ---------------------------------------------------------------------------

/// <summary>
/// Line style for one border side (the painted subset of CSS Backgrounds 3
/// §4.2 <c>border-style</c>). <see cref="None"/> covers <c>none</c>/<c>hidden</c>
/// (side not painted); <c>groove</c>/<c>ridge</c>/<c>inset</c>/<c>outset</c>
/// are mapped to <see cref="Solid"/> by the builder at this fidelity.
/// </summary>
public enum BorderSideStyle
{
    None,
    Solid,
    Dashed,
    Dotted,
    Double,
}

/// <summary>
/// Paints the four border sides of a box where at least one painted side uses
/// a non-solid style (dashed / dotted / double). <paramref name="Bounds"/> is
/// the border box. The backend draws each side separately between its corner
/// boundaries: for a square corner the horizontal sides own the corner and the
/// vertical sides start inside the adjacent band; for a rounded corner every
/// side's run stops at the radius tangent and the corner arc is painted as a
/// SOLID quarter ring (documented v1 simplification — dashes do not follow the
/// curve). Dash geometry per side: dashed = rectangular dashes at a 2:1
/// dash:gap ratio anchored at both run ends; dotted = round dots of diameter
/// equal to the side width spaced about twice the width apart; double = two
/// parallel strokes each one-third of the side width with the middle third
/// empty. The outline emitter reuses this primitive for non-solid outline
/// styles on the expanded ring box.
/// </summary>
public sealed record DrawBorderSides(
    Rect Bounds,
    CornerRadii Radii,
    double TopWidth,
    double RightWidth,
    double BottomWidth,
    double LeftWidth,
    CssColor TopColor,
    CssColor RightColor,
    CssColor BottomColor,
    CssColor LeftColor,
    BorderSideStyle TopStyle,
    BorderSideStyle RightStyle,
    BorderSideStyle BottomStyle,
    BorderSideStyle LeftStyle) : DisplayItem;

/// <summary>
/// Two stroked line segments through three points (P0→P1→P2), drawn with a
/// round-capped solid pen. Resolution-independent vector primitive for form
/// control glyphs: the checkbox check mark and the <c>&lt;select&gt;</c>
/// chevron are both a single three-point polyline. Coordinates are
/// page-space CSS px; <paramref name="Color"/> carries the element's resolved
/// <c>currentColor</c> so author <c>color</c> tints the glyph.
/// </summary>
public sealed record StrokeSegments(
    double X0, double Y0,
    double X1, double Y1,
    double X2, double Y2,
    CssColor Color,
    double Width) : DisplayItem;

// ---------------------------------------------------------------------------
// Filter Effects 1 — `filter` / `backdrop-filter` painting (Tier 4 item 18).
// Appended at the end per the shared-paint-file etiquette.
// ---------------------------------------------------------------------------

/// <summary>
/// Which Filter Effects 1 §10.1 shorthand function a <see cref="FilterFunction"/>
/// carries. The kinds map one-to-one onto the parse-side function names.
/// </summary>
public enum FilterFunctionKind
{
    Blur,
    Brightness,
    Contrast,
    Grayscale,
    Sepia,
    Saturate,
    HueRotate,
    Invert,
    Opacity,
    DropShadow,
}

/// <summary>
/// One resolved filter function in a `filter` / `backdrop-filter` chain.
/// <see cref="Amount"/> semantics depend on <see cref="Kind"/>:
/// <list type="bullet">
///   <item><see cref="FilterFunctionKind.Blur"/> — the blur radius in CSS px.</item>
///   <item><see cref="FilterFunctionKind.HueRotate"/> — the rotation in degrees.</item>
///   <item><see cref="FilterFunctionKind.DropShadow"/> — the shadow blur radius in
///   CSS px; <see cref="OffsetX"/>/<see cref="OffsetY"/> carry the offset and
///   <see cref="Color"/> the shadow color.</item>
///   <item>every other kind — the unit amount (1 = identity, already divided
///   out of a percentage by the builder).</item>
/// </list>
/// </summary>
public readonly record struct FilterFunction(
    FilterFunctionKind Kind,
    double Amount,
    double OffsetX = 0,
    double OffsetY = 0,
    CssColor? Color = null)
{
    /// <summary>True when this function leaves every pixel unchanged.</summary>
    internal bool IsNoOp() => Kind switch
    {
        FilterFunctionKind.Blur => !(Amount > 0),
        FilterFunctionKind.Brightness or FilterFunctionKind.Contrast or FilterFunctionKind.Saturate or FilterFunctionKind.Opacity => Amount == 1,
        FilterFunctionKind.Grayscale or FilterFunctionKind.Sepia or FilterFunctionKind.Invert => Amount == 0,
        FilterFunctionKind.HueRotate => Amount == 0 || Math.Abs(Amount % 360) < 1e-9,
        _ => false,
    };

    /// <summary>
    /// σ of the Gaussian for <c>blur(&lt;length&gt;)</c>. Filter Effects 1
    /// §10.1 defines the parameter AS the standard deviation, so σ = radius —
    /// unlike shadow blur radii, which are double the σ.
    /// </summary>
    internal static double BlurSigma(double radius) => Math.Max(0, radius);

    /// <summary>
    /// σ of the Gaussian for <c>drop-shadow()</c>'s blur radius — interpreted
    /// "as for box-shadow" per Filter Effects 1, i.e. radius/2, matching this
    /// repo's box-shadow rasterizer (<c>GaussianBlur(Blur / 2)</c>).
    /// </summary>
    internal static double ShadowSigma(double radius) => Math.Max(0, radius) / 2d;

    /// <summary>
    /// Padding (CSS px) the offscreen surface needs around the filtered
    /// content so the result is not cropped: 3σ per blur (the Gaussian tail —
    /// without it the layer edge samples transparent pixels and goes dark)
    /// plus the offset + 3σ of each drop-shadow.
    /// </summary>
    internal static double HaloPadding(IReadOnlyList<FilterFunction> filters)
    {
        double pad = 0;
        for (var i = 0; i < filters.Count; i++)
        {
            var f = filters[i];
            switch (f.Kind)
            {
                case FilterFunctionKind.Blur:
                    pad += Math.Ceiling(3 * BlurSigma(f.Amount)) + 2;
                    break;
                case FilterFunctionKind.DropShadow:
                    pad += Math.Ceiling(3 * ShadowSigma(f.Amount))
                           + Math.Max(Math.Abs(f.OffsetX), Math.Abs(f.OffsetY)) + 2;
                    break;
            }
        }
        return pad;
    }
}

/// <summary>
/// Opens an offscreen compositing group for CSS `filter` (Filter Effects 1
/// §10): all display items between this push and the matching
/// <see cref="PopFilter"/> — the element's own box paint plus its descendants —
/// are rendered into a transparent offscreen surface, the
/// <see cref="Filters"/> chain is applied IN ORDER, and the result is
/// composited back through the current canvas transform.
/// <see cref="Bounds"/> is the element's border box in page coordinates; the
/// backend grows the offscreen by the painted extents of the bracketed items
/// and by the chain's blur/offset halo (see
/// <see cref="FilterFunction.HaloPadding"/>).
/// </summary>
public sealed record PushFilter(Rect Bounds, IReadOnlyList<FilterFunction> Filters) : DisplayItem;

/// <summary>Pops the most recent <see cref="PushFilter"/> off the filter stack.</summary>
public sealed record PopFilter : DisplayItem
{
    public static PopFilter Instance { get; } = new();
}

/// <summary>
/// Opens an isolated group (Compositing and Blending 1): the items up to
/// the matching <see cref="PopBlendGroup"/> render into a transparent surface,
/// which is then blended with <see cref="Mode"/> and composited source-over onto
/// the content painted before it in the enclosing group. <see cref="Bounds"/>
/// is the group's border box in local coordinates; the backend grows it by the
/// painted extents of the bracketed items.
/// </summary>
public sealed record PushBlendGroup(Rect Bounds, BlendMode Mode) : DisplayItem
{
    /// <summary>
    /// True when the group is the backdrop root (Filter Effects 2 §3) of the
    /// <see cref="DrawBackdropFilter"/> items inside it, which then read only
    /// what the group painted. A group with a blend mode other than normal is
    /// always a backdrop root; a normal group is read through unless this is set.
    /// </summary>
    public bool BackdropRoot { get; init; }
}

/// <summary>Closes the most recent <see cref="PushBlendGroup"/>.</summary>
public sealed record PopBlendGroup : DisplayItem
{
    public static PopBlendGroup Instance { get; } = new();
}

/// <summary>
/// Applies `backdrop-filter` (Filter Effects 2 §6) at the element's paint
/// position. The backend reads what the element's backdrop root painted so
/// far under the border box <see cref="Bounds"/>, runs <see cref="Filters"/>
/// over it, and draws the result clipped to the border box rounded by
/// <see cref="Radii"/>. The element's own background and content follow this
/// item, so they paint over the filtered backdrop and stay sharp.
/// </summary>
/// <param name="Bounds">The border box, in the item's local coordinates.</param>
/// <param name="Radii">The border box's corner radii.</param>
/// <param name="Filters">The resolved filter chain, applied in order.</param>
/// <param name="EnclosingOwnGroups">How many offscreen groups the element
/// itself opens around this item: its <c>mix-blend-mode</c> group, its
/// <c>filter</c> and <c>opacity</c> group, its mask group, and for a later
/// fragment the backdrop root group it opens for its descendants, 0 to 4. The
/// backdrop is read outside them, and the filtered result composites inside
/// them.</param>
public sealed record DrawBackdropFilter(
    Rect Bounds,
    CornerRadii Radii,
    IReadOnlyList<FilterFunction> Filters,
    int EnclosingOwnGroups) : DisplayItem;
